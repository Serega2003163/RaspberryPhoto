using System;
using System.Globalization;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;

namespace RaspberryPhoto.Services;

public record GpsFix(double Lat, double Lon, DateTime Utc, double? SpeedKmh = null);

public class GpsService
{
    private readonly string _portName;
    private readonly int _baud;
    private SerialPort? _port;

    public GpsFix? LatestFix { get; private set; }

    public GpsService(string portName, int baud)
    {
        _portName = portName;
        _baud = baud;
    }

    public void Start(CancellationToken ct)
    {
        _port = new SerialPort(_portName, _baud)
        {
            NewLine = "\n",
            ReadTimeout = 1000
        };
        _port.Open();

        _ = Task.Run(() => ReadLoop(ct), ct);
    }

    private void ReadLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var line = _port!.ReadLine().Trim();
                if (line.StartsWith("$GPRMC") || line.StartsWith("$GNRMC"))
                {
                    var fix = TryParseRmc(line);
                    if (fix != null) LatestFix = fix;
                }
            }
            catch
            {
                // таймауты/мусор игнорим
            }
        }
    }

    private static GpsFix? TryParseRmc(string nmea)
    {
        var parts = nmea.Split(',');
        if (parts.Length < 8) return null;
        if (parts[2] != "A") return null;

        if (!TryNmeaToDeg(parts[3], parts[4], true, out var lat)) return null;
        if (!TryNmeaToDeg(parts[5], parts[6], false, out var lon)) return null;

        // parts[7] = speed in knots
        double? speedKmh = null;
        if (double.TryParse(parts[7], NumberStyles.Any, CultureInfo.InvariantCulture, out var knots))
            speedKmh = knots * 1.852; // knots -> km/h

        return new GpsFix(lat, lon, DateTime.UtcNow, speedKmh);
    }

    private static bool TryNmeaToDeg(string ddmm, string hemi, bool isLat, out double deg)
    {
        deg = 0;
        if (string.IsNullOrWhiteSpace(ddmm)) return false;

        var degLen = isLat ? 2 : 3;
        if (ddmm.Length < degLen + 2) return false;

        if (!double.TryParse(ddmm.Substring(0, degLen), NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
            return false;

        if (!double.TryParse(ddmm.Substring(degLen), NumberStyles.Any, CultureInfo.InvariantCulture, out var m))
            return false;

        deg = d + (m / 60.0);
        if (hemi == "S" || hemi == "W") deg = -deg;
        return true;
    }
}