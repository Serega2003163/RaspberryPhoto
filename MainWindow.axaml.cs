using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Features;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling;
using Mapsui.UI.Avalonia;
using NetTopologySuite.Geometries;
using RaspberryPhoto.ViewModels;
using System;
using System.Collections.Generic;

namespace RaspberryPhoto;

public partial class MainWindow : Window
{
    private MemoryLayer? _startLayer;
    private MemoryLayer? _routeLayer;
    private MemoryLayer? _shotsLayer;
    private MemoryLayer? _lastShotLayer;
    private MemoryLayer? _shotArrowLayer;

    private readonly List<IFeature> _shotPoints = new();
    private readonly List<Coordinate> _routeCoords = new();

    private bool _centeredOnce;

    // ===== START behavior flags =====
    private bool _startCenteredOnce;      // уже делали авто-центрирование старта
    private bool _startSetByUserClick;    // этот StartPointChanged пришёл из тапа по карте

    private MPoint? _lastShotWorld;
    private double? _lastShotHeadingDeg;
    private double _lastResolution = double.NaN;

    private DispatcherTimer? _viewportPollTimer;

    public MainWindow()
    {
        InitializeComponent();
        SetupMap();
        StartViewportPoll();
        HookMapClick();

        if (DataContext is MainViewModel vm)
        {
            vm.LastShotChanged += (_, e) =>
            {
                UpdateLastShotMarker(e.Lat, e.Lon, e.HeadingDeg);
            };

            vm.ShotPointAdded += (_, e) =>
            {
                AddShotPoint(e.Lat, e.Lon);
                AddRoutePoint(e.Lat, e.Lon);
            };

            vm.StartPointChanged += (_, e) =>
            {
                // Во время выбора старта:
                // - если точка пришла автоматически (не от клика) и это первый раз -> центрируем/приближаем один раз
                // - если точка от клика -> НИКОГДА не центрируем/зумим (чтобы карта не "откатывала")
                bool center = false;

                if (vm.IsSelectingStartPoint)
                {
                    if (!_startCenteredOnce && !_startSetByUserClick)
                    {
                        center = true;
                        _startCenteredOnce = true;
                    }
                }

                // После выбора старта (если вдруг будут изменения) — лучше не дергать зум вообще
                SetStartMarker(e.Lat, e.Lon, center: center);

                // сбрасываем флаг "это был клик"
                _startSetByUserClick = false;
            };

            vm.RouteCleared += (_, __) =>
            {
                ClearRouteAndShots();
            };
        }
    }

    private void SetupMap()
    {
        var map = new Mapsui.Map();
        map.Layers.Add(OpenStreetMap.CreateTileLayer());

        _startLayer = new MemoryLayer { Name = "Start" };
        _routeLayer = new MemoryLayer { Name = "Route" };
        _shotsLayer = new MemoryLayer { Name = "Shots" };
        _lastShotLayer = new MemoryLayer { Name = "LastShot" };
        _shotArrowLayer = new MemoryLayer { Name = "ShotArrow" };

        map.Layers.Add(_routeLayer);
        map.Layers.Add(_shotsLayer);
        map.Layers.Add(_lastShotLayer);
        map.Layers.Add(_shotArrowLayer);
        map.Layers.Add(_startLayer);

        MapCtrl.Map = map;
    }

    private void HookMapClick()
    {
        MapCtrl.PointerPressed += (_, e) =>
        {
            try
            {
                if (DataContext is not MainViewModel vm) return;
                if (!vm.IsSelectingStartPoint) return;

                var map = MapCtrl.Map;
                if (map?.Navigator?.Viewport == null) return;

                var p = e.GetPosition(MapCtrl);
                var world = map.Navigator.Viewport.ScreenToWorld(p.X, p.Y);
                if (world == null) return;

                var (lon, lat) = SphericalMercator.ToLonLat(world.X, world.Y);

                // помечаем что это пользовательский клик
                _startSetByUserClick = true;

                // VM обновит start, событие StartPointChanged сработает, но там center будет false
                vm.SetStartPointFromMap(lat, lon);

                // и сразу визуально поставим без центрирования
                SetStartMarker(lat, lon, center: false);

                e.Handled = true;
            }
            catch
            {
                // ignore
            }
        };
    }

    private void StartViewportPoll()
    {
        _viewportPollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };

        _viewportPollTimer.Tick += (_, __) =>
        {
            var map = MapCtrl.Map;
            if (map == null) return;

            var res = map.Navigator.Viewport.Resolution;

            if (!double.IsNaN(_lastResolution) && Math.Abs(res - _lastResolution) < 1e-12)
                return;

            _lastResolution = res;

            if (_lastShotWorld != null && _lastShotHeadingDeg != null)
            {
                _shotArrowLayer!.Features = new[] { BuildArrowLine(_lastShotWorld, _lastShotHeadingDeg.Value) };
                MapCtrl.Refresh();
            }
        };

        _viewportPollTimer.Start();
    }

    private void SetStartMarker(double lat, double lon, bool center)
    {
        var (x, y) = SphericalMercator.FromLonLat(lon, lat);

        var f = new GeometryFeature { Geometry = new Point(x, y) };
        f.Styles.Add(new SymbolStyle
        {
            SymbolScale = 1.35,
            Fill = new Brush(Color.Red),         // старт красный
            Outline = new Pen(Color.White, 4)
        });

        _startLayer!.Features = new[] { (IFeature)f };

        if (center)
        {
            var ptWorld = new MPoint(x, y);
            MapCtrl.Map!.Navigator.CenterOn(ptWorld);

            // одноразовое приближение (как было)
            MapCtrl.Map!.Navigator.ZoomTo(300);
        }

        MapCtrl.Refresh();
    }

    private void AddShotPoint(double lat, double lon)
    {
        var (x, y) = SphericalMercator.FromLonLat(lon, lat);

        var f = new GeometryFeature { Geometry = new Point(x, y) };
        f.Styles.Add(new SymbolStyle
        {
            SymbolScale = 0.9,
            Fill = new Brush(Color.Orange),
            Outline = new Pen(Color.White, 2)
        });

        _shotPoints.Add(f);
        _shotsLayer!.Features = _shotPoints.ToArray();
        MapCtrl.Refresh();
    }

    private void AddRoutePoint(double lat, double lon)
    {
        var (x, y) = SphericalMercator.FromLonLat(lon, lat);
        _routeCoords.Add(new Coordinate(x, y));

        if (_routeCoords.Count < 2)
            return;

        var line = new LineString(_routeCoords.ToArray());
        var lf = new GeometryFeature { Geometry = line };
        lf.Styles.Add(new VectorStyle
        {
            Line = new Pen(Color.Orange, 3)
        });

        _routeLayer!.Features = new[] { (IFeature)lf };
        MapCtrl.Refresh();
    }

    private void ClearRouteAndShots()
    {
        _shotPoints.Clear();
        _routeCoords.Clear();

        _shotsLayer!.Features = Array.Empty<IFeature>();
        _routeLayer!.Features = Array.Empty<IFeature>();
        _lastShotLayer!.Features = Array.Empty<IFeature>();
        _shotArrowLayer!.Features = Array.Empty<IFeature>();
        _startLayer!.Features = Array.Empty<IFeature>();

        _centeredOnce = false;

        _startCenteredOnce = false;
        _startSetByUserClick = false;

        _lastShotWorld = null;
        _lastShotHeadingDeg = null;

        MapCtrl.Refresh();
    }

    private void UpdateLastShotMarker(double lat, double lon, double? headingDeg)
    {
        var (x, y) = SphericalMercator.FromLonLat(lon, lat);
        var ptWorld = new MPoint(x, y);

        _lastShotWorld = ptWorld;
        _lastShotHeadingDeg = headingDeg;

        var pointFeature = new GeometryFeature { Geometry = new Point(x, y) };
        pointFeature.Styles.Add(new SymbolStyle
        {
            SymbolScale = 1.25,
            Fill = new Brush(Color.Red),
            Outline = new Pen(Color.White, 3)
        });

        _lastShotLayer!.Features = new[] { (IFeature)pointFeature };

        if (headingDeg != null)
            _shotArrowLayer!.Features = new[] { BuildArrowLine(ptWorld, headingDeg.Value) };
        else
            _shotArrowLayer!.Features = Array.Empty<IFeature>();

        if (!_centeredOnce)
        {
            _centeredOnce = true;
            MapCtrl.Map!.Navigator.CenterOn(ptWorld);
            MapCtrl.Map!.Navigator.ZoomTo(300);
        }

        _lastResolution = MapCtrl.Map!.Navigator.Viewport.Resolution;

        MapCtrl.Refresh();
    }

    private IFeature BuildArrowLine(MPoint originWorld, double headingDeg)
    {
        const double arrowPixels = 70;

        var resolution = MapCtrl.Map!.Navigator.Viewport.Resolution;
        var lengthMeters = arrowPixels * resolution;

        var rad = headingDeg * Math.PI / 180.0;

        var dx = Math.Sin(rad) * lengthMeters;
        var dy = Math.Cos(rad) * lengthMeters;

        var endWorld = new MPoint(originWorld.X + dx, originWorld.Y + dy);

        var line = new LineString(new[]
        {
            new Coordinate(originWorld.X, originWorld.Y),
            new Coordinate(endWorld.X, endWorld.Y)
        });

        var f = new GeometryFeature { Geometry = line };
        f.Styles.Add(new VectorStyle
        {
            Line = new Pen(Color.Red, 4)
        });

        return f;
    }

    private void OnZoomInClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => MapCtrl?.Map?.Navigator?.ZoomIn();

    private void OnZoomOutClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => MapCtrl?.Map?.Navigator?.ZoomOut();

    private void OnExitClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try { Close(); }
        finally { Environment.Exit(0); }
    }

    private void OnTabPreviewClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is RaspberryPhoto.ViewModels.MainViewModel vm)
            vm.SelectedTabIndex = 0;
    }

    private void OnTabPhotoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is RaspberryPhoto.ViewModels.MainViewModel vm)
            vm.SelectedTabIndex = 1;
    }

    private void OnTabMapClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is RaspberryPhoto.ViewModels.MainViewModel vm)
            vm.SelectedTabIndex = 2;
    }
}