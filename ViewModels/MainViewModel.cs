using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RaspberryPhoto.Infrastructure;
using RaspberryPhoto.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace RaspberryPhoto.ViewModels;

public enum LocationSource
{
    PrimaryGps,
    Sim868Gnss,
    Sim868Cell,
    None
}

public class MainViewModel : NotifyBase
{
    // =========================
    // Process state
    // =========================
    private enum ProcessState { Idle, SelectingStart, Capturing }
    private ProcessState _state = ProcessState.Idle;

    private void SetState(ProcessState s)
    {
        if (_state == s) return;
        _state = s;

        RaisePropertyChanged(nameof(CanTakeTestPhoto));
        RaisePropertyChanged(nameof(CanUseStartStopFromPreview));
        RaisePropertyChanged(nameof(ShowConfirmStartOnMap));
    }

    // =========================
    // Session storage (one folder + route.json + photos)
    // =========================
    private string? _sessionDir;
    private string? _routeJsonPath;
    private int _photoIndex;
    private DateTime _sessionStartedUtc;

    private double? _startLat;
    private double? _startLon;
    private bool _startConfirmed;

    private bool _hasStartPointCandidate;
    public bool HasStartPointCandidate
    {
        get => _hasStartPointCandidate;
        private set
        {
            if (Set(ref _hasStartPointCandidate, value))
                RaisePropertyChanged(nameof(ShowConfirmStartOnMap));
        }
    }

    // Управление кнопками/видимостью без конвертеров
    public bool CanUseStartStopFromPreview => _state != ProcessState.SelectingStart;
    public bool ShowConfirmStartOnMap => _state == ProcessState.SelectingStart && HasStartPointCandidate;

    private readonly List<RoutePhotoItem> _items = new();

    private record RoutePhotoItem(
        DateTime Utc,
        double Lat,
        double Lon,
        string PhotoFile,
        string Source,
        double? SpeedKmh,
        double? HeadingDeg
    );

    private sealed class RouteFile
    {
        public int Version { get; set; } = 1;
        public DateTime StartedAtUtc { get; set; }
        public DateTime? FinishedAtUtc { get; set; }
        public object? Thresholds { get; set; }
        public object? StartPoint { get; set; }
        public List<RoutePhotoItem> Items { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    // =========================
    // Location fallback state
    // =========================
    private CombainGeolocationClient? _combain;

    private volatile GpsFix? _bestFix;
    private volatile LocationSource _bestSource = LocationSource.None;

    // throttling Combain calls
    private DateTime _lastCellLocateUtc = DateTime.MinValue;
    private GpsFix? _lastCellFix;
    private const int CellLocateMinSeconds = 20;
    private CellSnapshot? _lastCellSnapshot;

    // GNSS polling throttle
    private DateTime _lastGnssPollUtc = DateTime.MinValue;
    private GpsFix? _lastGnssFix;
    private const int GnssPollMinMs = 1000;

    // last accepted fix for jump filter
    private GpsFix? _lastAcceptedFix;
    private static readonly TimeSpan FixFreshTtl = TimeSpan.FromSeconds(15);

    // rules per spec
    private const double MaxJumpMeters = 100.0;
    private const double MaxSpeedKmh = 100.0;

    // capture gating by speed/motion
    private const double MinMoveSpeedKmh = 2.0;

    // =========================
    // Mobile Internet indicator
    // =========================
    private string _netText = "📶 Mobile: ?";
    private IBrush _netBrush = Brushes.Gray;

    public string NetText { get => _netText; set => Set(ref _netText, value); }
    public IBrush NetBrush { get => _netBrush; set => Set(ref _netBrush, value); }

    // =========================
    // UI flags
    // =========================
    public bool CanTakeTestPhoto => _state == ProcessState.Idle;
    public bool IsGpsSelected => _bestSource == LocationSource.PrimaryGps;
    public bool IsGsmGnssSelected => _bestSource == LocationSource.Sim868Gnss;
    public bool IsCellSelected => _bestSource == LocationSource.Sim868Cell;

    private LocationSource _currentSource = LocationSource.None;
    public LocationSource CurrentSource
    {
        get => _currentSource;
        private set => Set(ref _currentSource, value);
    }

    // =========================
    // UI texts
    // =========================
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

    // source indicator
    private string _locationSourceText = "Источник: —";
    private IBrush _locationSourceBrush = Brushes.Gray;

    public string LocationSourceText { get => _locationSourceText; set => Set(ref _locationSourceText, value); }
    public IBrush LocationSourceBrush { get => _locationSourceBrush; set => Set(ref _locationSourceBrush, value); }

    // extra debug status
    private string _gpsStatusText = "GPS: —";
    public string GpsStatusText { get => _gpsStatusText; set => Set(ref _gpsStatusText, value); }

    private string _gsmStatusText = "SIM868: —";
    public string GsmStatusText { get => _gsmStatusText; set => Set(ref _gsmStatusText, value); }

    private string _gnssStatusText = "GNSS: —";
    public string GnssStatusText { get => _gnssStatusText; set => Set(ref _gnssStatusText, value); }

    private string _locationPipelineText = "Локация: —";
    public string LocationPipelineText { get => _locationPipelineText; set => Set(ref _locationPipelineText, value); }

    // =========================
    // Tabs (только один SelectedTabIndex!)
    // =========================
    private int _selectedTabIndex;

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (Set(ref _selectedTabIndex, value))
            {
                RaisePropertyChanged(nameof(IsPreviewVisible));
                RaisePropertyChanged(nameof(IsPhotoVisible));
                RaisePropertyChanged(nameof(IsMapVisible));
            }
        }
    }

    public bool IsPreviewVisible => SelectedTabIndex == 0;
    public bool IsPhotoVisible => SelectedTabIndex == 1;
    public bool IsMapVisible => SelectedTabIndex == 2;

    private bool IsPreviewTab => SelectedTabIndex == 0;

    // =========================
    // Preview
    // =========================
    private readonly PreviewService _preview = new();
    private CancellationTokenSource? _previewCts;

    private byte[]? _latestPreviewJpeg;
    private readonly object _frameLock = new();
    private long _lastUiFrameMs;

    private Bitmap? _liveImage;
    private Bitmap? _currentImage;

    public Bitmap? LiveImage { get => _liveImage; set => Set(ref _liveImage, value); }
    public Bitmap? CurrentImage { get => _currentImage; set => Set(ref _currentImage, value); }

    // rotation
    private int _imageRotationDeg = 0;
    public int ImageRotationDeg
    {
        get => _imageRotationDeg;
        set
        {
            value = PreviewService.NormalizeRotation(value);
            Set(ref _imageRotationDeg, value);
        }
    }

    // selecting start point (bindable)
    private bool _isSelectingStartPoint;
    public bool IsSelectingStartPoint
    {
        get => _isSelectingStartPoint;
        private set
        {
            if (Set(ref _isSelectingStartPoint, value))
            {
                RaisePropertyChanged(nameof(CanUseStartStopFromPreview));
                RaisePropertyChanged(nameof(ShowConfirmStartOnMap));
            }
        }
    }

    // =========================
    // Services
    // =========================
    private readonly GpsService _gps = new("/dev/ttyAMA2", 9600);
    private readonly ImuService _imu = new(i2cBusId: 1, address: 0x28, mountYawDeg: 0.0, magneticDeclinationDeg: 0.0);
    private readonly GsmService _gsm = new(portName: "/dev/ttyAMA0", baudRate: 115200, pwrKeyBcmPin: 21);
    private readonly MobileInternetService _net = new();

    private readonly CancellationTokenSource _sensorsCts = new();

    // capture loop
    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;

    // =========================
    // Commands
    // =========================
    public ICommand TakeOnceCommand { get; }
    public ICommand StartStopCommand { get; }
   
    // =========================
    // Events to Map
    // =========================
    public event EventHandler<LastShotEventArgs>? LastShotChanged;
    public class LastShotEventArgs : EventArgs
    {
        public double Lat { get; }
        public double Lon { get; }
        public double? HeadingDeg { get; }
        public LastShotEventArgs(double lat, double lon, double? headingDeg)
        {
            Lat = lat;
            Lon = lon;
            HeadingDeg = headingDeg;
        }
    }

    public event EventHandler<ShotPointEventArgs>? ShotPointAdded;
    public event EventHandler<StartPointEventArgs>? StartPointChanged;
    public event EventHandler? RouteCleared;

    public sealed class ShotPointEventArgs : EventArgs
    {
        public double Lat { get; }
        public double Lon { get; }
        public ShotPointEventArgs(double lat, double lon) { Lat = lat; Lon = lon; }
    }

    public sealed class StartPointEventArgs : EventArgs
    {
        public double Lat { get; }
        public double Lon { get; }
        public StartPointEventArgs(double lat, double lon) { Lat = lat; Lon = lon; }
    }

    // =========================
    // ctor
    // =========================
    public MainViewModel()
    {
        TakeOnceCommand = new AsyncCommand(TakeOnceAsync);
        StartStopCommand = new Command(StartStopToggle);

        SelectedTabIndex = 0;

        if (Design.IsDesignMode)
        {
            Status = "DesignMode";
            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            Status = "Windows режим: превью/железо отключены";
            GpsText = "GPS: (только на Raspberry)";
            HeadingText = "Azimuth: (только на Raspberry)";
            return;
        }

        StartPreviewAlways();

        _gps.Start(_sensorsCts.Token);
        _imu.Start(_sensorsCts.Token);
        _gsm.Start(_sensorsCts.Token);

        var apiKey = Environment.GetEnvironmentVariable("COMBAIN_API_KEY") ?? "";
        _combain = string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new CombainGeolocationClient(new HttpClient(), apiKey);

        // 1) Ensure modem powered on + GNSS enabled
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

        // 2) PPP internet up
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

        // 3) Indicator loop
        _ = Task.Run(() => NetIndicatorLoop(_sensorsCts.Token));

        _ = SensorsUiLoop();
    }

    // =========================
    // Net indicator loop
    // =========================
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

    // =========================
    // Preview start
    // =========================
    private void StartPreviewAlways()
    {
        _previewCts = new CancellationTokenSource();

        _ = Task.Run(async () =>
        {
            try
            {
                await _preview.StartAsync(
                    width: 1920,
                    height: 1080,
                    fps: 30,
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
        lock (_frameLock)
            _latestPreviewJpeg = jpg;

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

    // =========================
    // Map -> set start point
    // =========================
    public void SetStartPointFromMap(double lat, double lon)
    {
        _startLat = lat;
        _startLon = lon;
        HasStartPointCandidate = true;

        StartPointChanged?.Invoke(this, new StartPointEventArgs(lat, lon));
        _ = Task.Run(() => FlushRouteJsonAsync(null));
    }

    // =========================
    // Sensors UI loop
    // =========================
    private async Task SensorsUiLoop()
    {
        while (!_sensorsCts.IsCancellationRequested)
        {
            var heading = _imu.LatestHeadingDeg;

            (var bestFix, var src) = await GetBestFixAsync(_sensorsCts.Token);

            _bestFix = bestFix;
            _bestSource = src;
            CurrentSource = src;

            if (bestFix != null)
                _lastAcceptedFix = bestFix;

            var sp = bestFix?.SpeedKmh;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ApplySourceIndicator(src);
                RaiseSourceUi();

                if (IsPreviewTab)
                {
                    GpsText = bestFix == null
                        ? "GPS: нет фикса"
                        : $"GPS: {bestFix.Lat:F6}, {bestFix.Lon:F6} (UTC {bestFix.Utc:HH:mm:ss})";

                    HeadingText = heading == null ? "Azimuth: ---" : $"Azimuth: {heading:0.0}°";
                    SpeedText = sp == null ? "Speed: ---" : $"Speed: {sp:0.0} km/h";
                }

                LocationPipelineText = src switch
                {
                    LocationSource.PrimaryGps => "Локация: GPS",
                    LocationSource.Sim868Gnss => "Локация: SIM868 GNSS",
                    LocationSource.Sim868Cell => "Локация: CELL (Combain)",
                    _ => "Локация: —"
                };
            });

            // Если в процессе съемки вообще пропала геолокация — стоп
            if (_state == ProcessState.Capturing && bestFix == null)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Status = "Ошибка: не удалось определить геолокацию. Съемка остановлена.";
                    StartStopText = "Запустить процесс";
                });

                StopCapturingAndFinalize();
                return;
            }

            await Task.Delay(500);
        }
    }

    // =========================
    // Manual shot (test) — только в Idle
    // =========================
    private async Task TakeOnceAsync()
    {
        if (_state != ProcessState.Idle)
            return;

        try
        {
            Status = "Снимок…";

            byte[]? jpg;
            lock (_frameLock) jpg = _latestPreviewJpeg;
            if (jpg == null)
            {
                Status = "Нет кадра превью";
                return;
            }

            await ShowImageAsync(jpg);

            var fix = _bestFix;
            var heading = _imu.LatestHeadingDeg;

            if (fix != null)
                LastShotChanged?.Invoke(this, new LastShotEventArgs(fix.Lat, fix.Lon, heading));

            Status = "Готово";
        }
        catch (Exception ex)
        {
            Status = "Ошибка: " + ex.Message;
        }
    }

    // =========================
    // Start/Confirm/Stop button
    // =========================
    private void StartStopToggle()
    {
        // STOP
        if (_state == ProcessState.Capturing)
        {
            StopCapturingAndFinalize();
            return;
        }

        // CONFIRM START
        if (_state == ProcessState.SelectingStart)
        {
            if (_startLat == null || _startLon == null)
            {
                Status = "Выбери точку старта на карте";
                return;
            }

            _startConfirmed = true;
            IsSelectingStartPoint = false;
            SetState(ProcessState.Capturing);

            // ✅ После подтверждения — на превью
            SelectedTabIndex = 0;

            StartStopText = "Остановить";
            Status = "Запущено (1 фото/сек)";

            _ = Task.Run(() => FlushRouteJsonAsync(null));

            _captureCts = new CancellationTokenSource();
            _captureTask = Task.Run(() => CaptureLoopAsync(_captureCts.Token));
            return;
        }

        // START -> select start on map
        SetState(ProcessState.SelectingStart);
        IsSelectingStartPoint = true;
        _startConfirmed = false;

        HasStartPointCandidate = false;

        StartNewSession();
        RouteCleared?.Invoke(this, EventArgs.Empty);

        // переходим на карту
        SelectedTabIndex = 2;

        // старт по текущей геолокации (если есть)
        var bf = _bestFix;
        if (bf != null)
            SetStartPointFromMap(bf.Lat, bf.Lon);

        StartStopText = "Подтвердить старт";
        Status = "Выбери старт на карте и нажми 'Подтвердить старт'";
    }

    private void StopCapturingAndFinalize()
    {
        try { _captureCts?.Cancel(); } catch { }

        _captureCts = null;
        SetState(ProcessState.Idle);
        IsSelectingStartPoint = false;

        StartStopText = "Запустить процесс";
        Status = "Остановлено";

        _ = Task.Run(() => FlushRouteJsonAsync(DateTime.UtcNow));
    }

    // =========================
    // Capture loop: 1 photo/sec
    // =========================
    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

            while (await timer.WaitForNextTickAsync(ct))
            {
                var fix = _bestFix;
                var src = _bestSource;

                if (fix == null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Status = "Нет геолокации");
                    continue;
                }

                if (!ShouldCaptureNow(fix, src))
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Status = "Ожидание движения…");
                    continue;
                }

                byte[]? jpg;
                lock (_frameLock) jpg = _latestPreviewJpeg;
                if (jpg == null) continue;

                await ShowImageAsync(jpg);

                var heading = _imu.LatestHeadingDeg;
                var rotated = PreviewService.RotateJpeg(jpg, ImageRotationDeg);

                var saved = await SavePhotoToSessionAsync(rotated, fix, heading, src, ct);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    LastSavedText = "Сохранено: " + Path.GetFileName(saved);
                    Status = "Запущено (1 фото/сек)";
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Status = "Ошибка: " + ex.Message);
        }
    }

    private bool ShouldCaptureNow(GpsFix? fix, LocationSource src)
    {
        if (fix?.SpeedKmh != null)
            return fix.SpeedKmh.Value >= MinMoveSpeedKmh;

        return _imu.IsMoving == true;
    }

    private async Task ShowImageAsync(byte[] jpg)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            using var ms = new MemoryStream(jpg);
            CurrentImage = new Bitmap(ms);
        });
    }

    // =========================
    // Session save: photo + append item + flush route.json + raise map events
    // =========================
    private async Task<string> SavePhotoToSessionAsync(
        byte[] jpg,
        GpsFix fix,
        double? heading,
        LocationSource src,
        CancellationToken ct)
    {
        if (_sessionDir == null || _routeJsonPath == null)
            throw new InvalidOperationException("Сессия не инициализирована.");

        var fileName = $"IMG_{++_photoIndex:0000}.jpg";
        var jpgPath = Path.Combine(_sessionDir, fileName);

        await File.WriteAllBytesAsync(jpgPath, jpg, ct);

        _items.Add(new RoutePhotoItem(
            Utc: DateTime.UtcNow,
            Lat: fix.Lat,
            Lon: fix.Lon,
            PhotoFile: fileName,
            Source: src.ToString(),
            SpeedKmh: fix.SpeedKmh,
            HeadingDeg: heading
        ));

        await FlushRouteJsonAsync(null, ct);

        ShotPointAdded?.Invoke(this, new ShotPointEventArgs(fix.Lat, fix.Lon));
        LastShotChanged?.Invoke(this, new LastShotEventArgs(fix.Lat, fix.Lon, heading));

        return jpgPath;
    }

    private void StartNewSession()
    {
        _items.Clear();
        _photoIndex = 0;
        _sessionStartedUtc = DateTime.UtcNow;

        _lastAcceptedFix = null;

        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "RaspberryPhoto",
            DateTime.UtcNow.ToString("yyyy-MM-dd"),
            DateTime.UtcNow.ToString("HHmmss"));

        Directory.CreateDirectory(baseDir);

        _sessionDir = baseDir;
        _routeJsonPath = Path.Combine(baseDir, "route.json");

        _ = Task.Run(() => FlushRouteJsonAsync(null));
    }

    private async Task FlushRouteJsonAsync(DateTime? finishedAtUtc, CancellationToken ct = default)
    {
        if (_routeJsonPath == null) return;

        var payload = new RouteFile
        {
            StartedAtUtc = _sessionStartedUtc,
            FinishedAtUtc = finishedAtUtc,
            Thresholds = new
            {
                maxSpeedKmh = MaxSpeedKmh,
                maxJumpMeters = MaxJumpMeters,
                minPhotoSpeedKmh = MinMoveSpeedKmh
            },
            StartPoint = (_startLat != null && _startLon != null)
                ? new { lat = _startLat, lon = _startLon, confirmed = _startConfirmed }
                : null,
            Items = new List<RoutePhotoItem>(_items)
        };

        var tmp = _routeJsonPath + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(payload, JsonOpts), ct);
        File.Move(tmp, _routeJsonPath, overwrite: true);
    }

    // =========================
    // Fix validation per your rules
    // =========================
    private bool IsCandidateOk(GpsFix? fix)
    {
        if (fix == null) return false;

        if ((DateTime.UtcNow - fix.Utc) > FixFreshTtl)
            return false;

        if (double.IsNaN(fix.Lat) || double.IsNaN(fix.Lon))
            return false;

        if (Math.Abs(fix.Lat) < 0.000001 && Math.Abs(fix.Lon) < 0.000001)
            return false;

        if (fix.Lat < -90 || fix.Lat > 90 || fix.Lon < -180 || fix.Lon > 180)
            return false;

        if (fix.SpeedKmh != null && fix.SpeedKmh.Value > MaxSpeedKmh)
            return false;

        if (_lastAcceptedFix != null)
        {
            var dist = HaversineMeters(_lastAcceptedFix.Lat, _lastAcceptedFix.Lon, fix.Lat, fix.Lon);
            if (dist > MaxJumpMeters)
                return false;
        }

        return true;
    }

    private static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371000.0;
        static double ToRad(double d) => d * Math.PI / 180.0;

        var dLat = ToRad(lat2 - lat1);
        var dLon = ToRad(lon2 - lon1);

        var a =
            Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
            Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) *
            Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return R * c;
    }

    // =========================
    // Fallback chain per your rules
    // =========================
    private async Task<(GpsFix? fix, LocationSource src)> GetBestFixAsync(CancellationToken ct)
    {
        var gpsFix = _gps.LatestFix;

        if ((DateTime.UtcNow - _lastGnssPollUtc).TotalMilliseconds >= GnssPollMinMs)
        {
            _lastGnssPollUtc = DateTime.UtcNow;
            try { _lastGnssFix = await _gsm.TryGetGnssFixAsync(ct); }
            catch { }
        }

        var gnssFix = _lastGnssFix;

        var gpsOk = IsCandidateOk(gpsFix);
        var gnssOk = IsCandidateOk(gnssFix);

        // по твоей логике: приоритет GNSS, потом GPS
        if (gnssOk)
            return (gnssFix, LocationSource.Sim868Gnss);

        if (gpsOk)
            return (gpsFix, LocationSource.PrimaryGps);

        // если обе не подходят — пробуем Cell
        if (_combain != null)
        {
            if (_lastCellFix != null && (DateTime.UtcNow - _lastCellLocateUtc).TotalSeconds < CellLocateMinSeconds)
                return (_lastCellFix, LocationSource.Sim868Cell);

            var snap = await _gsm.GetCellSnapshotAsync(ct);
            if (snap != null)
            {
                _lastCellSnapshot = snap;

                var cellFix = await _combain.LocateByCellsAsync(snap, ct);
                if (IsCandidateOk(cellFix))
                {
                    _lastCellFix = cellFix;
                    _lastCellLocateUtc = DateTime.UtcNow;
                    return (cellFix, LocationSource.Sim868Cell);
                }
            }
        }

        return (null, LocationSource.None);
    }

    // =========================
    // Source UI
    // =========================
    private void ApplySourceIndicator(LocationSource src)
    {
        switch (src)
        {
            case LocationSource.PrimaryGps:
                LocationSourceText = "Источник: GPS";
                LocationSourceBrush = Brushes.LimeGreen;
                break;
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

    private void RaiseSourceUi()
    {
        RaisePropertyChanged(nameof(IsGpsSelected));
        RaisePropertyChanged(nameof(IsGsmGnssSelected));
        RaisePropertyChanged(nameof(IsCellSelected));
    }
}