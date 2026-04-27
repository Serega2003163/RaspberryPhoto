using System;
using System.Device.I2c;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace RaspberryPhoto.Services;

// Чтение ориентации из BNO055 через Quaternion (устойчиво к крену/тангажу)
// и перевод в heading (yaw) + монтажная поправка.
public class ImuService
{
    private readonly int _busId;
    private readonly int _address;
    public bool? IsMoving { get; private set; }

    public double? LatestHeadingDeg { get; private set; }

    // --- BNO055 registers ---
    private const byte REG_OPR_MODE = 0x3D;

    // Quaternion data registers (8 bytes: w,x,y,z; each is 16-bit signed)
    private const byte REG_QUATERNION_DATA_W_LSB = 0x20;
    private const byte REG_LIA_DATA_X_LSB = 0x28; // 0x28..0x2D (6 bytes)

    // Operation modes
    private const byte MODE_CONFIG = 0x00;
    private const byte MODE_NDOF = 0x0C;

    // Монтажная поправка (у тебя датчик развернут в корпусе)
    // По умолчанию 180° вокруг вертикальной оси.
    private readonly double _mountYawDeg;

    // Если хочешь согласовать с iPhone "True North", можно добавить склонение (градусы)
    // Например для Самары это около +10..+12 (примерно), но лучше брать точное по месту.
    private readonly double _magneticDeclinationDeg;

    public ImuService(int i2cBusId, int address, double mountYawDeg = 0.0, double magneticDeclinationDeg = 0.0)
    {
        _busId = i2cBusId;
        _address = address;
        _mountYawDeg = mountYawDeg;
        _magneticDeclinationDeg = magneticDeclinationDeg;
    }

    public void Start(CancellationToken ct)
    {
        _ = Task.Run(() => Loop(ct), ct);
    }

    private async Task Loop(CancellationToken ct)
    {
        var settings = new I2cConnectionSettings(_busId, _address);
        using var i2c = I2cDevice.Create(settings);

        // Включаем NDOF, чтобы работал компас/фьюзинг
        try
        {
            WriteByte(i2c, REG_OPR_MODE, MODE_CONFIG);
            await Task.Delay(20, ct);
            WriteByte(i2c, REG_OPR_MODE, MODE_NDOF);
            await Task.Delay(80, ct);
        }
        catch
        {
            // если не вышло — всё равно попробуем читать
        }

        var buf = new byte[8];
        var accBuf = new byte[6];

        // пороги
        const double moveThresholdMps2 = 0.25; // чувствительность
        const int smoothWindow = 8;           // сглаживание
        var ring = new double[smoothWindow];
        int ringPos = 0;
        double ringSum = 0;

        // кватернион монтажа: поворот вокруг Z (вертикали) на mountYawDeg
        var mountRad = (float)(_mountYawDeg * Math.PI / 180.0);
        var qMount = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, mountRad);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                ReadBytes(i2c, REG_QUATERNION_DATA_W_LSB, buf);

                // порядок в BNO055: W, X, Y, Z
                short wRaw = (short)(buf[0] | (buf[1] << 8));
                short xRaw = (short)(buf[2] | (buf[3] << 8));
                short yRaw = (short)(buf[4] | (buf[5] << 8));
                short zRaw = (short)(buf[6] | (buf[7] << 8));

                // scale 1/16384
                const float scale = 1.0f / 16384.0f;
                var w = wRaw * scale;
                var x = xRaw * scale;
                var y = yRaw * scale;
                var z = zRaw * scale;

                // Quaternion в System.Numerics: (x,y,z,w)
                var q = new Quaternion(x, y, z, w);
                if (q.LengthSquared() < 1e-6f)
                {
                    await Task.Delay(50, ct);
                    continue;
                }

                q = Quaternion.Normalize(q);

                // применяем монтаж: поворачиваем систему координат датчика -> устройства
                // (часто нужно qMount * q)
                q = Quaternion.Normalize(Quaternion.Multiply(qMount, q));

                var yawDeg = -YawFromQuaternionDeg(q);

                // склонение (если надо "true north")
                yawDeg = Normalize360(yawDeg + _magneticDeclinationDeg);

                LatestHeadingDeg = yawDeg;
                ReadBytes(i2c, REG_LIA_DATA_X_LSB, accBuf);
                short axRaw = (short)(accBuf[0] | (accBuf[1] << 8));
                short ayRaw = (short)(accBuf[2] | (accBuf[3] << 8));
                short azRaw = (short)(accBuf[4] | (accBuf[5] << 8));

                // scale: 1 LSB = 1 mg = 0.00981 m/s^2 (для LIA тоже так обычно)
                const double liaScale = 0.00981;
                var ax = axRaw * liaScale;
                var ay = ayRaw * liaScale;
                var az = azRaw * liaScale;

                // модуль линейного ускорения
                var a = Math.Sqrt(ax * ax + ay * ay + az * az);

                // сгладим
                ringSum -= ring[ringPos];
                ring[ringPos] = a;
                ringSum += a;
                ringPos = (ringPos + 1) % smoothWindow;

                var aAvg = ringSum / smoothWindow;

                // движение если ускорение “живёт”
                IsMoving = aAvg >= moveThresholdMps2;

                await Task.Delay(50, ct);
            }
            catch
            {
                await Task.Delay(200, ct);
            }
        }
    }

    // yaw (heading) из кватерниона (стандартная формула)
    private static double YawFromQuaternionDeg(Quaternion q)
    {
        // yaw (Z axis rotation)
        // yaw = atan2(2(wz + xy), 1 - 2(y^2 + z^2))
        double siny = 2.0 * (q.W * q.Z + q.X * q.Y);
        double cosy = 1.0 - 2.0 * (q.Y * q.Y + q.Z * q.Z);
        var yaw = Math.Atan2(siny, cosy);
        return Normalize360(yaw * 180.0 / Math.PI);
    }

    private static double Normalize360(double deg)
    {
        deg %= 360.0;
        if (deg < 0) deg += 360.0;
        return deg;
    }

    private static void WriteByte(I2cDevice dev, byte reg, byte value)
    {
        Span<byte> data = stackalloc byte[2] { reg, value };
        dev.Write(data);
    }

    private static void ReadBytes(I2cDevice dev, byte reg, Span<byte> buffer)
    {
        dev.WriteByte(reg);
        dev.Read(buffer);
    }
}
