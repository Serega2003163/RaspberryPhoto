using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RaspberryPhoto.Infrastructure;
using RaspberryPhoto.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace RaspberryPhoto.ViewModels;

public enum LocationSource
{
    Sim868Gnss,
    Sim868Cell,
    None
}

public class MainViewModel : NotifyBase
{
    private enum ProcessState { Idle, Capturing }
    private ProcessState _state = ProcessState.Idle;

    private void SetState(ProcessState s)
    {
        if (_state == s) return;
        _state = s;
        RaisePropertyChanged(nameof(CanTakeTestPhoto));
    }

    // Session storage
    private string? _sessionDir;
    private int _photoIndex;

    // Location
    private CombainGeolocationClient? _combain;
    private volatile GpsFix? _bestFix;
    private volatile LocationSource _bestSource = LocationSource.None;

    private DateTime _lastCellLocateUtc = DateTime.MinValue;
    private GpsFix? _lastCellFix;
    private const int CellLocateMinSeconds = 20;

    private DateTime _lastGnssPollUtc = DateTime.MinValue;
    private GpsFix? _lastGnssFix;
    private const int GnssPollMinMs = 1000;

    // Mobile Internet indicator
    private string _netText = "📶 Mobile: ?";
    private IBrush _netBrush = Brushes.Gray;
    public string NetText { get => _netText; set => Set(ref _netText, value); }
    public IBrush NetBrush { get => _netBrush; set => Set(ref _netBrush, value); }

    // UI texts
    private string _status = "Готов";
    private string _gpsText = "GPS: ---";
    private string _headingText = "Azimuth: ---";
    private string _speedText = "Speed: ---";
    private string _lastSavedText = "";
    private string _startStopText = "Запустить процесс";

    public string Status { get => _status; set => Set(ref _status, value); }
    public string GpsText { get => _gpsText; set => Set(ref _gpsText, value); }
    public string HeadingText { get => _headingText; set => Set(ref _headingText, value); }
    public string SpeedText { get => _speedText; set => Set(ref _speedText, value); }
    public string LastSavedText { get => _lastSavedText; set => Set(ref _lastSavedText, value); }
    public string StartStopText { get => _startStopText; set => Set(ref _startStopText, value); }

    private string _locationSourceText = "Источник: —";
    private IBrush _locationSourceBrush = Brushes.Gray;
    public string LocationSourceText { get => _locationSourceText; set => Set(ref _locationSourceText, value); }
    public IBrush LocationSourceBrush { get => _locationSourceBrush; set => Set(ref _locationSourceBrush, value); }

    private string _gsmStatusText = "SIM868: —";
    public string GsmStatusText { get => _gsmStatusText; set => Set(ref _gsmStatusText, value); }

    private string _gnssStatusText = "GNSS: —";
    public string GnssStatusText { get => _gnssStatusText; set => Set(ref _gnssStatusText, value); }

    // Preview
    private readonly PreviewService _preview = new();
    private CancellationTokenSource? _previewCts;
    private byte[]? _latestPreviewJpeg;
    private readonly object _frameLock = new();
    private long _lastUiFrameMs;
    private Bitmap? _liveImage;
    public Bitmap? LiveImage { get => _liveImage; set => Set(ref _liveImage, value); }

    private int _imageRotationDeg = 0;
    public int ImageRotationDeg
    {
        get => _imageRotationDeg;
        set => Set(ref _imageRotationDeg, PreviewService.NormalizeRotation(value));
    }

    // Services
    private readonly ImuService _imu = new(i2cBusId: 1, address: 0x28, mountYawDeg: 0.0, magneticDeclinationDeg: 0.0);
    private readonly GsmService _gsm = new(portName: "/dev/ttyAMA0", baudRate: 115200, pwrKeyBcmPin: 21);
    private readonly MobileInternetService _net = new();
    private readonly CancellationTokenSource _sensorsCts = new();

    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;

    // Commands
    public ICommand TakeOnceCommand { get; }
    public ICommand StartStopCommand { get; }

    public bool CanTakeTestPhoto => _state == ProcessState.Idle;

    public MainViewModel()
    {
        TakeOnceCommand = new AsyncCommand(TakeOnceAsync);
        StartStopCommand = new Command(StartStopToggle);

        if (Design.IsDesignMode)
        {
            Status = "DesignMode";
            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            Status = "Windows режим: превью/железо отключены";
            return;
        }

        StartPreviewAlways();
        _imu.Start(_sensorsCts.Token);
        _gsm.Start(_sensorsCts.Token);

        var apiKey = Environment.GetEnvironmentVariable("COMBAIN_API_KEY") ?? "";
        _combain = string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new CombainGeolocationClient(new HttpClient(), apiKey);

        // Ensure modem powered on + GNSS enabled
        _ = Task.Run(async () =>
        {
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    GsmStatusText = "SIM868: проверка AT…";
                    GnssStatusText = "GNSS: —";
                });

                var ok = await _gsm.EnsurePoweredOnAsync(_sensorsCts.Token);
                await Dispatcher.UIThread.InvokeAsync(() => GsmStatusText = ok ? "SIM868: OK" : "SIM868: не отвечает");

                if (ok)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => GnssStatusText = "GNSS: включаю…");
                    await _gsm.EnableGnssAsync(_sensorsCts.Token);
                    await Dispatcher.UIThread.InvokeAsync(() => GnssStatusText = "GNSS: ON");
                }
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    GsmStatusText = "SIM868: ошибка";
                    GnssStatusText = "GNSS: ошибка";
                    Status = "SIM868/GNSS: " + ex.Message;
                });
            }
        });

        // PPP internet up
        _ = Task.Run(async () =>
        {
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => Status = "Поднимаю мобильный интернет…");
                await _net.UpAsync(_sensorsCts.Token);
                await Task.Delay(2000, _sensorsCts.Token);
                await Dispatcher.UIThread.InvokeAsync(() => Status = "Мобильный интернет: OK");
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() => Status = "Интернет не поднялся: " + ex.Message);
            }
        });

        _ = Task.Run(() => NetIndicatorLoop(_sensorsCts.Token));
        _ = SensorsUiLoop();
    }

    private async Task NetIndicatorLoop(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        while (!ct.IsCancellationRequested)
        {
            string iface = DetectLikelyMobileInterface();
            bool linkUp = IsInterfaceUp(iface);
            bool internetOk = await HasInternetAsync(http, ct);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!linkUp)
                {
                    NetText = $"📶 {iface}: link down";
                    NetBrush = Brushes.Gray;
                    return;
                }
                if (internetOk)
                {
                    NetText = $"📶 {iface}: Online";
                    NetBrush = Brushes.LimeGreen;
                }
                else
                {
                    NetText = $"📶 {iface}: Offline";
                    NetBrush = Brushes.Orange;
                }
            });
            await Task.Delay(2000, ct);
        }
    }

    private static async Task<bool> HasInternetAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "http://clients3.google.com/generate_204");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)resp.StatusCode == 204 || resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static string DetectLikelyMobileInterface()
    {
        if (Directory.Exists("/sys/class/net/ppp0")) return "ppp0";
        if (Directory.Exists("/sys/class/net/wwan0")) return "wwan0";
        if (Directory.Exists("/sys/class/net/usb0")) return "usb0";
        if (Directory.Exists("/sys/class/net/wlan0")) return "wlan0";
        if (Directory.Exists("/sys/class/net/eth0")) return "eth0";
        return "net";
    }

    private static bool IsInterfaceUp(string iface)
    {
        try
        {
            var path = $"/sys/class/net/{iface}/operstate";
            if (!File.Exists(path)) return false;
            var s = File.ReadAllText(path).Trim();
            return s.Equals("up", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void StartPreviewAlways()
    {
        _previewCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await _preview.StartAsync(
                    width: 1920, height: 1080, fps: 30,
                    onJpegFrame: OnPreviewFrame,
                    ct: _previewCts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() => Status = "Ошибка превью: " + ex.Message);
            }
        });
    }

    private void OnPreviewFrame(byte[] jpg)
    {
        lock (_frameLock) _latestPreviewJpeg = jpg;
        var now = Stopwatch.GetTimestamp();
        var ms = (long)(now * 1000.0 / Stopwatch.Frequency);
        if (ms - _lastUiFrameMs < 50) return;
        _lastUiFrameMs = ms;

        _ = Dispatcher.UIThread.InvokeAsync(() =>
        {
            using var msStream = new MemoryStream(jpg);
            LiveImage = new Bitmap(msStream);
        });
    }

    private async Task TakeOnceAsync()
    {
        if (_state != ProcessState.Idle) return;
        try
        {
            Status = "Снимок…";
            byte[]? jpg;
            lock (_frameLock) jpg = _latestPreviewJpeg;
            if (jpg == null) { Status = "Нет кадра превью"; return; }

            var fix = _bestFix;
            var heading = _imu.LatestHeadingDeg;
            var rotated = PreviewService.RotateJpeg(jpg, ImageRotationDeg);
            await SavePhotoAsync(rotated);
            Status = "Готово";
        }
        catch (Exception ex) { Status = "Ошибка: " + ex.Message; }
    }

    private void StartStopToggle()
    {
        if (_state == ProcessState.Capturing)
        {
            StopCapturing();
            return;
        }

        SetState(ProcessState.Capturing);
        StartNewSession();
        StartStopText = "Остановить";
        Status = "Запущено (1 фото/сек)";

        _captureCts = new CancellationTokenSource();
        _captureTask = Task.Run(() => CaptureLoopAsync(_captureCts.Token));
    }

    private void StopCapturing()
    {
        try { _captureCts?.Cancel(); } catch { }
        _captureCts = null;
        SetState(ProcessState.Idle);
        StartStopText = "Запустить процесс";
        Status = "Остановлено";
    }

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(ct))
            {
                byte[]? jpg;
                lock (_frameLock) jpg = _latestPreviewJpeg;
                if (jpg == null) continue;

                var rotated = PreviewService.RotateJpeg(jpg, ImageRotationDeg);
                var saved = await SavePhotoAsync(rotated);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    LastSavedText = "Сохранено: " + Path.GetFileName(saved);
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Status = "Ошибка: " + ex.Message);
        }
    }

    private async Task<string> SavePhotoAsync(byte[] jpg)
    {
        if (_sessionDir == null)
            throw new InvalidOperationException("Сессия не инициализирована.");

        var fileName = $"IMG_{++_photoIndex:0000}.jpg";
        var jpgPath = Path.Combine(_sessionDir, fileName);
        await File.WriteAllBytesAsync(jpgPath, jpg);
        return jpgPath;
    }

    private void StartNewSession()
    {
        _photoIndex = 0;
        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "RaspberryPhoto",
            DateTime.UtcNow.ToString("yyyy-MM-dd"),
            DateTime.UtcNow.ToString("HHmmss"));
        Directory.CreateDirectory(baseDir);
        _sessionDir = baseDir;
    }

    private async Task SensorsUiLoop()
    {
        while (!_sensorsCts.IsCancellationRequested)
        {
            var heading = _imu.LatestHeadingDeg;
            (var bestFix, var src) = await GetBestFixAsync(_sensorsCts.Token);
            _bestFix = bestFix;
            _bestSource = src;

            var sp = bestFix?.SpeedKmh;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ApplySourceIndicator(src);
                GpsText = bestFix == null
                    ? "GPS: нет фикса"
                    : $"GPS: {bestFix.Lat:F6}, {bestFix.Lon:F6} (UTC {bestFix.Utc:HH:mm:ss})";
                HeadingText = heading == null ? "Azimuth: ---" : $"Azimuth: {heading:0.0}°";
                SpeedText = sp == null ? "Speed: ---" : $"Speed: {sp:0.0} km/h";
            });

            await Task.Delay(500);
        }
    }

    private async Task<(GpsFix? fix, LocationSource src)> GetBestFixAsync(CancellationToken ct)
    {
        // 1. GNSS (SIM868) — приоритет
        if ((DateTime.UtcNow - _lastGnssPollUtc).TotalMilliseconds >= GnssPollMinMs)
        {
            _lastGnssPollUtc = DateTime.UtcNow;
            try { _lastGnssFix = await _gsm.TryGetGnssFixAsync(ct); }
            catch { }
        }
        if (_lastGnssFix != null)
            return (_lastGnssFix, LocationSource.Sim868Gnss);

        // 2. Cell (Combain) — fallback
        if (_combain != null)
        {
            if (_lastCellFix != null && (DateTime.UtcNow - _lastCellLocateUtc).TotalSeconds < CellLocateMinSeconds)
                return (_lastCellFix, LocationSource.Sim868Cell);

            try
            {
                var snap = await _gsm.GetCellSnapshotAsync(ct);
                if (snap != null)
                {
                    var cellFix = await _combain.LocateByCellsAsync(snap, ct);
                    if (cellFix != null)
                    {
                        _lastCellFix = cellFix;
                        _lastCellLocateUtc = DateTime.UtcNow;
                        return (cellFix, LocationSource.Sim868Cell);
                    }
                }
            }
            catch { }
        }

        return (null, LocationSource.None);
    }

    private void ApplySourceIndicator(LocationSource src)
    {
        switch (src)
        {
            case LocationSource.Sim868Gnss:
                LocationSourceText = "Источник: GSM GNSS (SIM868)";
                LocationSourceBrush = Brushes.Gold;
                break;
            case LocationSource.Sim868Cell:
                LocationSourceText = "Источник: GSM Cell (Combain)";
                LocationSourceBrush = Brushes.Orange;
                break;
            default:
                LocationSourceText = "Источник: —";
                LocationSourceBrush = Brushes.Gray;
                break;
        }
    }
}