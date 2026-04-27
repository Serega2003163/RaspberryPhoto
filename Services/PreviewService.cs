using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace RaspberryPhoto.Services;

public sealed class PreviewService : IDisposable
{
    private Process? _proc;

    public Task StartAsync(int width, int height, int fps, Action<byte[]> onJpegFrame, CancellationToken ct)
    {
        if (width <= 0) width = 2028;
        if (height <= 0) height = 1520;
        if (fps <= 0) fps = 30;

        var psi = new ProcessStartInfo
        {
            FileName = "rpicam-vid",
            // никаких --rotation 90 тут НЕ добавляем
            Arguments = $"-n --codec mjpeg --width {width} --height {height} --framerate {fps} -t 0 -o -",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        _proc = Process.Start(psi) ?? throw new Exception("Не удалось запустить rpicam-vid");

        _ = Task.Run(async () =>
        {
            try { _ = await _proc.StandardError.ReadToEndAsync(); } catch { }
        }, ct);

        return ReadMjpegFramesAsync(_proc.StandardOutput.BaseStream, onJpegFrame, ct);
    }

    private static async Task ReadMjpegFramesAsync(Stream stream, Action<byte[]> onFrame, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        int soi = -1;

        while (!ct.IsCancellationRequested)
        {
            var read = await stream.ReadAsync(buf, 0, buf.Length, ct);
            if (read <= 0) break;

            ms.Write(buf, 0, read);

            var data = ms.GetBuffer();
            var len = (int)ms.Length;

            int i = 0;
            while (i < len - 1)
            {
                if (soi < 0)
                {
                    if (data[i] == 0xFF && data[i + 1] == 0xD8) soi = i; // SOI
                    i++;
                    continue;
                }

                if (data[i] == 0xFF && data[i + 1] == 0xD9) // EOI
                {
                    var end = i + 2;
                    var frameLen = end - soi;

                    var jpg = new byte[frameLen];
                    Buffer.BlockCopy(data, soi, jpg, 0, frameLen);
                    onFrame(jpg);

                    var remaining = len - end;
                    Buffer.BlockCopy(data, end, data, 0, remaining);
                    ms.SetLength(remaining);

                    len = remaining;
                    soi = -1;
                    i = 0;
                    continue;
                }

                i++;
            }
        }
    }

    /// <summary>
    /// Поворачивает JPEG на 0/90/180/270 и возвращает новый JPEG.
    /// Использовать для сохранения на диск (НЕ для каждого кадра превью).
    /// </summary>
    public static byte[] RotateJpeg(byte[] jpegBytes, int rotationDeg, int quality = 92)
    {
        rotationDeg = NormalizeRotation(rotationDeg);
        if (rotationDeg == 0) return jpegBytes;

        using var input = SKData.CreateCopy(jpegBytes);
        using var codec = SKCodec.Create(input);
        if (codec == null) return jpegBytes;

        using var src = SKBitmap.Decode(codec);
        if (src == null) return jpegBytes;

        using var dst = new SKBitmap(
            rotationDeg is 90 or 270 ? src.Height : src.Width,
            rotationDeg is 90 or 270 ? src.Width : src.Height);

        using (var canvas = new SKCanvas(dst))
        {
            switch (rotationDeg)
            {
                case 90:
                    canvas.Translate(dst.Width, 0);
                    canvas.RotateDegrees(90);
                    break;
                case 180:
                    canvas.Translate(dst.Width, dst.Height);
                    canvas.RotateDegrees(180);
                    break;
                case 270:
                    canvas.Translate(0, dst.Height);
                    canvas.RotateDegrees(270);
                    break;
            }

            canvas.DrawBitmap(src, 0, 0);
        }

        using var image = SKImage.FromBitmap(dst);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 0, 100));
        return encoded.ToArray();
    }

    public static int NormalizeRotation(int deg)
    {
        deg %= 360;
        if (deg < 0) deg += 360;

        // приводим к 0/90/180/270
        var r = (int)Math.Round(deg / 90.0) * 90;
        r %= 360;
        if (r < 0) r += 360;
        return r;
    }

    public void Stop()
    {
        try
        {
            if (_proc != null && !_proc.HasExited)
                _proc.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            _proc?.Dispose();
            _proc = null;
        }
    }

    public void Dispose() => Stop();
}
