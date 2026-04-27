// GsmService.cs
// Raspberry Pi + SIM868 (UART: /dev/ttyAMA0)
// Features:
// - probe modem via AT; if not alive -> pulse PWRKEY via GPIO; probe again
// - background read loop for URC/logs
// - GNSS: AT+CGNSPWR=1, AT+CGNSINF (GpsFix?)
// - Cell snapshot: AT+CREG=2, AT+CGREG=2, AT+CENG=3, AT+CENG? (+ neighbors) + AT+COPS?

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Device.Gpio;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RaspberryPhoto.Services;

public record CellTower(int Mcc, int Mnc, int Lac, int Cid, int? RxLev = null);
public record CellSnapshot(CellTower Serving, List<CellTower> Neighbors, string? OperatorName);

public sealed class GsmService : IDisposable
{
    public string PortName { get; }
    public int BaudRate { get; }
    public int PwrKeyBcmPin { get; }

    private SerialPort? _port;
    private Task? _readTask;
    private readonly object _portLock = new();

    // GPIO only on Linux
    private readonly GpioController? _gpio;
    private bool _pinOpened;
    private bool _disposed;

    // Командный лок, чтобы не перемешивать ответы
    private readonly SemaphoreSlim _cmdLock = new(1, 1);

    // Очередь строк, которые пришли от модема (для SendAtCommandAsync)
    private readonly ConcurrentQueue<string> _rxLines = new();

    // Для UI/диагностики
    public string? LastLine { get; private set; }

    // Сырые строки (можно логировать)
    public event Action<string>? OnLine;

    // URC / асинхронные уведомления (RING, +CMTI, +CREG:, etc.)
    public event Action<string>? OnUrc;

    public GsmService(
        string portName = "/dev/ttyAMA0",
        int baudRate = 115200,
        int pwrKeyBcmPin = 21,
        PinNumberingScheme gpioScheme = PinNumberingScheme.Logical)
    {
        PortName = portName;
        BaudRate = baudRate;
        PwrKeyBcmPin = pwrKeyBcmPin;

        if (OperatingSystem.IsLinux())
            _gpio = new GpioController(gpioScheme);
    }

    public void Start(CancellationToken ct)
    {
        ThrowIfDisposed();

        lock (_portLock)
        {
            if (_port?.IsOpen == true) return;

            _port = new SerialPort(PortName, BaudRate)
            {
                Encoding = Encoding.ASCII,
                NewLine = "\r\n", // SIM868 обычно \r\n
                ReadTimeout = 1000,
                WriteTimeout = 1000,
                DtrEnable = true,
                RtsEnable = true
            };

            _port.Open();
        }

        _readTask = Task.Run(() => ReadLoop(ct), ct);
    }

    private void ReadLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var line = _port!.ReadLine();
                if (line == null) continue;

                line = line.Trim();
                if (line.Length == 0) continue;

                LastLine = line;
                OnLine?.Invoke(line);

                _rxLines.Enqueue(line);

                // Если прямо сейчас не выполняется команда — считаем это URC
                if (_cmdLock.CurrentCount == 1)
                    OnUrc?.Invoke(line);
            }
            catch (TimeoutException)
            {
                // норм: просто нет данных
            }
            catch
            {
                Thread.Sleep(200);
            }
        }
    }

    public async Task<bool> EnsurePoweredOnAsync(
        CancellationToken ct = default,
        int probeTriesBefore = 2,
        int probeTriesAfter = 6,
        int probeTimeoutMs = 800,
        int pwrKeyPulseMs = 1500,
        int bootWaitMs = 6000)
    {
        ThrowIfDisposed();

        if (await IsAliveAsync(probeTriesBefore, probeTimeoutMs, ct).ConfigureAwait(false))
            return true;

        await PulsePwrKeyAsync(pwrKeyPulseMs, bootWaitMs, ct).ConfigureAwait(false);

        if (await IsAliveAsync(probeTriesAfter, probeTimeoutMs, ct).ConfigureAwait(false))
        {
            _ = await TryInitAsync(ct).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public async Task<bool> IsAliveAsync(int tries = 3, int timeoutMs = 800, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (_port?.IsOpen != true)
            Start(ct);

        for (int i = 0; i < tries; i++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var resp = await SendAtCommandAsync("AT", timeoutMs, ct).ConfigureAwait(false);
                if (resp.Contains("\nOK", StringComparison.OrdinalIgnoreCase) ||
                    resp.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        return false;
    }

    public async Task PulsePwrKeyAsync(int pulseMs = 1500, int bootWaitMs = 6000, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (!OperatingSystem.IsLinux() || _gpio == null)
            throw new PlatformNotSupportedException("GPIO PWRKEY pulse is supported only on Linux on Raspberry Pi.");

        EnsureGpioPinOpen();

        _gpio.Write(PwrKeyBcmPin, PinValue.High);
        await Task.Delay(pulseMs, ct).ConfigureAwait(false);

        _gpio.Write(PwrKeyBcmPin, PinValue.Low);
        await Task.Delay(bootWaitMs, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Send AT command and collect response until OK/ERROR or timeout.
    /// Uses already-opened port (Start()).
    /// </summary>
    public async Task<string> SendAtCommandAsync(string command, int timeoutMs = 1500, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (_port?.IsOpen != true)
            Start(ct);

        await _cmdLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // очистим очередь принятых строк (чтобы не подхватить старые URC)
            while (_rxLines.TryDequeue(out _)) { }

            _port!.Write(command.Trim() + "\r");

            var sb = new StringBuilder();
            var start = Environment.TickCount;

            while (Environment.TickCount - start < timeoutMs)
            {
                ct.ThrowIfCancellationRequested();

                while (_rxLines.TryDequeue(out var line))
                {
                    sb.AppendLine(line);

                    var t = line.Trim();
                    if (IsFinal(t))
                        return sb.ToString();
                }

                await Task.Delay(20, ct).ConfigureAwait(false);
            }

            return sb.ToString();
        }
        finally
        {
            _cmdLock.Release();
        }
    }

    private static bool IsFinal(string line)
        => line.Equals("OK", StringComparison.OrdinalIgnoreCase)
           || line.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
           || line.StartsWith("+CME ERROR", StringComparison.OrdinalIgnoreCase)
           || line.StartsWith("+CMS ERROR", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> TryInitAsync(CancellationToken ct)
    {
        try
        {
            await SendAtCommandAsync("ATE0", 1200, ct).ConfigureAwait(false);
            await SendAtCommandAsync("AT+CMEE=2", 1200, ct).ConfigureAwait(false);
            await SendAtCommandAsync("AT+CFUN=1", 2000, ct).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    // ---------------- GNSS (SIM868) ----------------

    public Task EnableGnssAsync(CancellationToken ct = default)
        => SendAtCommandAsync("AT+CGNSPWR=1", 2000, ct);

    public async Task<GpsFix?> TryGetGnssFixAsync(CancellationToken ct = default, int timeoutMs = 2500)
    {
        await EnableGnssAsync(ct).ConfigureAwait(false);
        var resp = await SendAtCommandAsync("AT+CGNSINF", timeoutMs, ct).ConfigureAwait(false);
        return Sim868GnssParser.TryParseCgnsinf(resp);
    }

    private static class Sim868GnssParser
    {
        public static GpsFix? TryParseCgnsinf(string resp)
        {
            var line = resp.Split('\n')
                .Select(x => x.Trim())
                .FirstOrDefault(x => x.StartsWith("+CGNSINF:", StringComparison.OrdinalIgnoreCase));

            if (line == null) return null;

            var data = line[(line.IndexOf(':') + 1)..].Trim();
            var p = data.Split(',');

            // +CGNSINF: <GNSS run>,<Fix status>,<UTC>,<Lat>,<Lon>,<MSL Alt>,<Speed over ground>,<Course>,...
            // indices:        0         1        2     3     4        5            6              7
            if (p.Length < 8) return null;

            var run = p[0].Trim();
            var fix = p[1].Trim();
            if (run != "1" || fix != "1") return null;

            var latStr = p[3].Trim();
            var lonStr = p[4].Trim();
            if (string.IsNullOrEmpty(latStr) || string.IsNullOrEmpty(lonStr)) return null;

            if (!double.TryParse(latStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var lat)) return null;
            if (!double.TryParse(lonStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var lon)) return null;

            double? speedKmh = null;
            var spStr = p[6].Trim();
            // В SIMCom обычно Speed over ground = км/ч (но встречается и m/s в некоторых прошивках)
            // Для SIM868 чаще км/ч. Если увидишь маленькие числа типа 0.3 при езде — тогда это m/s, домножим на 3.6.
            if (double.TryParse(spStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var sp))
            {
                // грубая эвристика: если sp < 20 и ты точно едешь быстрее — возможно m/s, но лучше руками проверить.
                speedKmh = sp;
            }

            return new GpsFix(lat, lon, DateTime.UtcNow, speedKmh);
        }
    }

    // ---------------- CELL (SIM868) ----------------

    public async Task<string?> GetOperatorNameAsync(CancellationToken ct = default)
    {
        var resp = await SendAtCommandAsync("AT+COPS?", 1500, ct).ConfigureAwait(false);
        // +COPS: 0,0,"MTS"
        var line = resp.Split('\n').Select(x => x.Trim())
            .FirstOrDefault(x => x.StartsWith("+COPS:", StringComparison.OrdinalIgnoreCase));

        if (line == null) return null;

        var q1 = line.IndexOf('"');
        if (q1 < 0) return null;
        var q2 = line.IndexOf('"', q1 + 1);
        if (q2 < 0) return null;

        return line.Substring(q1 + 1, q2 - q1 - 1);
    }

    public async Task<CellSnapshot?> GetCellSnapshotAsync(CancellationToken ct = default)
    {
        // расширенный режим регистрации (LAC/CID)
        await SendAtCommandAsync("AT+CREG=2", 1500, ct).ConfigureAwait(false);
        await SendAtCommandAsync("AT+CGREG=2", 1500, ct).ConfigureAwait(false);

        // инженерка с соседями
        await SendAtCommandAsync("AT+CENG=3", 1500, ct).ConfigureAwait(false);

        var op = await GetOperatorNameAsync(ct).ConfigureAwait(false);
        var ceng = await SendAtCommandAsync("AT+CENG?", 2500, ct).ConfigureAwait(false);

        return Sim868CellParser.Parse(ceng, op);
    }

    private static class Sim868CellParser
    {
        // +CENG: 0,"250,01,200f,1e69,37,63"
        private static readonly Regex CengLine = new(@"^\+CENG:\s*(\d+),""([^""]+)""\s*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static CellSnapshot? Parse(string resp, string? operatorName)
        {
            var lines = resp.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0);

            CellTower? serving = null;
            var neighbors = new List<CellTower>();

            foreach (var line in lines)
            {
                var m = CengLine.Match(line);
                if (!m.Success) continue;

                var idx = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var payload = m.Groups[2].Value;
                var parts = payload.Split(',');

                if (parts.Length < 4) continue;

                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mcc)) continue;
                if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mnc)) continue;
                if (!TryParseHex(parts[2], out var lac)) continue;
                if (!TryParseHex(parts[3], out var cid)) continue;

                int? rx = null;
                if (parts.Length >= 5 && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rxlev))
                    rx = rxlev;

                var tower = new CellTower(mcc, mnc, lac, cid, rx);

                if (idx == 0) serving = tower;
                else neighbors.Add(tower);
            }

            if (serving == null) return null;
            return new CellSnapshot(serving, neighbors, operatorName);
        }

        private static bool TryParseHex(string s, out int value)
            => int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private void EnsureGpioPinOpen()
    {
        if (_pinOpened) return;

        _gpio!.OpenPin(PwrKeyBcmPin, PinMode.Output);
        _gpio.Write(PwrKeyBcmPin, PinValue.Low);
        _pinOpened = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(GsmService));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _port?.Close();
            _port?.Dispose();
        }
        catch { }

        try
        {
            if (_gpio != null && _pinOpened && _gpio.IsPinOpen(PwrKeyBcmPin))
            {
                _gpio.Write(PwrKeyBcmPin, PinValue.Low);
                _gpio.ClosePin(PwrKeyBcmPin);
            }
        }
        catch { }

        _gpio?.Dispose();
        _cmdLock.Dispose();
    }
}
