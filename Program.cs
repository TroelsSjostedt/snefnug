using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using Bitmap = System.Drawing.Bitmap;
using BitmapInterpolationMode = Vortice.Direct2D1.BitmapInterpolationMode;
using Color = System.Drawing.Color;
using D2DAlphaMode = Vortice.DCommon.AlphaMode;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;
using Rectangle = System.Drawing.Rectangle;

namespace Snefnug;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(true, "Snefnug.SingleInstance", out bool isFirst);
        if (!isFirst) return;

        // Physical pixels on every monitor, so one bitmap pixel is one screen pixel.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        // --demo starts with snow already on the ground, to show the plow without waiting.
        // --no-auto-pause keeps snowing in full screen and while locked.
        Application.Run(new SnowApp(
            demo: Array.IndexOf(args, "--demo") >= 0,
            autoPause: Array.IndexOf(args, "--no-auto-pause") < 0,
            // --storm starts in the Snestorm density, for showing off.
            density: Array.IndexOf(args, "--storm") >= 0 ? Density.Storm : Density.Normal));
    }
}

internal enum Density { Light = 75, Normal = 150, Heavy = 300, Storm = 1500 }

/// <summary>Owns one overlay window per monitor, the frame timer and the tray icon.</summary>
internal sealed class SnowApp : ApplicationContext
{
    // Timer intervals in milliseconds: about 30 frames per second while snowing,
    // one wake-up per second while paused.
    private const int RunningInterval = 30, PausedInterval = 1000;

    private readonly List<SnowWindow> _windows = new();
    private Gpu _gpu = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = RunningInterval };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly NotifyIcon _tray;
    private readonly Icon _trayImage;
    private readonly bool _demo, _autoPause;
    private Density _density = Density.Normal;
    private bool _userPaused;
    private string? _autoPauseReason;
    private volatile bool _sessionLocked;
    private double _lastFrame;
    private int _topmostCountdown, _stateCountdown;

    private bool Paused => _userPaused || _autoPauseReason != null;

    public SnowApp(bool demo, bool autoPause, Density density)
    {
        _density = density;
        _demo = demo;
        _autoPause = autoPause;
        _trayImage = DrawTrayIcon();
        _tray = new NotifyIcon
        {
            Icon = _trayImage,
            Text = "Snefnug",
            ContextMenuStrip = BuildMenu(),
            Visible = true,
        };

        CreateWindows();
        SystemEvents.DisplaySettingsChanged += (_, _) => CreateWindows();
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _sessionLocked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) _sessionLocked = false;
        };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    private void CreateWindows()
    {
        foreach (SnowWindow window in _windows) window.Dispose();
        _windows.Clear();
        foreach (Screen screen in Screen.AllScreens)
        {
            var window = new SnowWindow(_gpu, screen.Bounds, _density, _demo);
            _windows.Add(window);
            if (!Paused) window.Show();
        }
    }

    private void OnTick()
    {
        // Re-check about once per second whether snowing makes sense right now.
        if (--_stateCountdown <= 0)
        {
            _stateCountdown = Paused ? 1 : 1000 / RunningInterval;
            string? reason = FindAutoPauseReason();
            if (reason != _autoPauseReason)
            {
                _autoPauseReason = reason;
                ApplyPause();
            }
        }
        if (Paused) return;

        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastFrame;
        _lastFrame = now;

        // Other topmost windows (taskbar, menus) can climb above us; climb back regularly.
        bool raise = --_topmostCountdown <= 0;
        if (raise) _topmostCountdown = 60;

        System.Drawing.Point cursor = Cursor.Position;
        try
        {
            foreach (SnowWindow window in _windows)
            {
                window.Advance(now, Math.Min(dt, 0.1), cursor);
                if (raise) window.RaiseToTop();
            }
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            // The graphics device was lost (driver update, sleep, docking): start over with a new one.
            foreach (SnowWindow window in _windows) window.Dispose();
            _windows.Clear();
            _gpu.Dispose();
            _gpu = new Gpu();
            CreateWindows();
        }
    }

    /// <summary>Returns why snow should be paused automatically, or null when it should fall.</summary>
    private string? FindAutoPauseReason()
    {
        if (!_autoPause) return null;
        if (_sessionLocked) return "skærmen er låst";
        // QUNS_BUSY is deliberately not used: Windows reports it for our own screen-sized windows,
        // which made the snow hide and show itself once per second.
        if (Native.SHQueryUserNotificationState(out int state) == 0
            && state is Native.QUNS_NOT_PRESENT or Native.QUNS_RUNNING_D3D_FULL_SCREEN or Native.QUNS_PRESENTATION_MODE)
            return "fuldskærm";
        if (IsForegroundWindowFullScreen()) return "fuldskærm";
        return null;
    }

    /// <summary>True when another program's window in the foreground covers its whole monitor.</summary>
    private static bool IsForegroundWindowFullScreen()
    {
        IntPtr window = Native.GetForegroundWindow();
        if (window == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(window, out uint processId);
        if (processId == (uint)Environment.ProcessId) return false;

        // The desktop and the taskbar also span the screen but are not full-screen programs.
        var className = new System.Text.StringBuilder(64);
        Native.GetClassName(window, className, className.Capacity);
        if (className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;

        if (!Native.GetWindowRect(window, out Native.RECT r)) return false;
        Rectangle monitor = Screen.FromHandle(window).Bounds;
        return r.Left <= monitor.Left && r.Top <= monitor.Top && r.Right >= monitor.Right && r.Bottom >= monitor.Bottom;
    }

    private void ApplyPause()
    {
        bool paused = Paused;
        foreach (SnowWindow window in _windows)
        {
            if (paused) window.Hide(); else window.Show();
        }
        _timer.Interval = paused ? PausedInterval : RunningInterval;
        _stateCountdown = 0;
        _tray.Text = _userPaused ? "Snefnug (pause)"
                   : _autoPauseReason != null ? $"Snefnug (pause: {_autoPauseReason})"
                   : "Snefnug";
    }

    private ContextMenuStrip BuildMenu()
    {
        var pause = new ToolStripMenuItem("Pause") { CheckOnClick = true };
        pause.CheckedChanged += (_, _) =>
        {
            _userPaused = pause.Checked;
            ApplyPause();
        };

        var density = new ToolStripMenuItem("Mængde");
        foreach ((string text, Density value) in new[] { ("Let", Density.Light), ("Normal", Density.Normal), ("Tæt", Density.Heavy), ("Snestorm", Density.Storm) })
        {
            var item = new ToolStripMenuItem(text) { Checked = value == _density };
            item.Click += (_, _) =>
            {
                _density = value;
                foreach (SnowWindow window in _windows) window.SetDensity(value);
                foreach (ToolStripMenuItem other in density.DropDownItems) other.Checked = ReferenceEquals(other, item);
            };
            density.DropDownItems.Add(item);
        }

        var exit = new ToolStripMenuItem("Afslut");
        exit.Click += (_, _) => ExitThread();

        var menu = new ContextMenuStrip();
        menu.Items.Add(pause);
        menu.Items.Add(density);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exit);
        return menu;
    }

    private static Icon DrawTrayIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var pen = new System.Drawing.Pen(Color.FromArgb(120, 190, 255), 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            // Six-armed snowflake: three lines through the centre.
            for (int arm = 0; arm < 3; arm++)
            {
                double angle = arm * Math.PI / 3;
                float dx = (float)(Math.Cos(angle) * 13), dy = (float)(Math.Sin(angle) * 13);
                g.DrawLine(pen, 16 - dx, 16 - dy, 16 + dx, 16 + dy);
            }
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _trayImage.Dispose();
            foreach (SnowWindow window in _windows) window.Dispose();
            _gpu.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Graphics objects shared by all overlay windows.</summary>
internal sealed unsafe class Gpu : IDisposable
{
    public const int FlakeSpriteSize = 64;
    public static readonly D2DPixelFormat PixelFormat = new(Format.B8G8R8A8_UNorm, D2DAlphaMode.Premultiplied);

    public readonly ID3D11Device Device;
    public readonly IDXGIFactory2 Factory;
    public readonly ID2D1DeviceContext3 Context;
    public readonly IDCompositionDevice Composition;
    public readonly ID2D1Bitmap1 FlakeSprite;

    public Gpu()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, null!, out ID3D11Device? device).CheckError();
        Device = device!;
        using IDXGIDevice dxgiDevice = Device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        Factory = adapter.GetParent<IDXGIFactory2>();
        using ID2D1Factory1 d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded);
        using ID2D1Device d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
        using (ID2D1DeviceContext context = d2dDevice.CreateDeviceContext(DeviceContextOptions.None))
            Context = context.QueryInterface<ID2D1DeviceContext3>();
        // Sprite batches require aliased mode; everything drawn here is a pixel-aligned or soft-edged bitmap anyway.
        Context.AntialiasMode = AntialiasMode.Aliased;
        Composition = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        FlakeSprite = CreateFlakeSprite();
    }

    public ID2D1Bitmap1 CreateBitmap(int width, int height, uint[] pixels)
    {
        fixed (uint* data = pixels)
            return Context.CreateBitmap(new SizeI(width, height), (IntPtr)data, (uint)(width * 4), new BitmapProperties1(PixelFormat));
    }

    /// <summary>One soft round flake; every flake on screen is this image scaled and faded.</summary>
    private ID2D1Bitmap1 CreateFlakeSprite()
    {
        const int size = FlakeSpriteSize;
        var pixels = new uint[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = x + 0.5 - size / 2.0, dy = y + 0.5 - size / 2.0;
                double t = Math.Sqrt(dx * dx + dy * dy) / (size / 2.0);
                if (t >= 1) continue;

                // White core fading into a faint blue halo, so flakes stay visible on white backgrounds.
                double alpha = t < 0.45 ? 1 - t * 0.18
                             : t < 0.75 ? 0.92 - (t - 0.45) * 1.5
                             : 0.47 * (1 - t) * 4;
                double halo = Math.Clamp((t - 0.45) / 0.3, 0, 1);
                uint a = (uint)(alpha * 255 + 0.5);
                uint r = (uint)((255 - 105 * halo) * alpha + 0.5);
                uint g = (uint)((255 - 65 * halo) * alpha + 0.5);
                uint b = (uint)((255 - 20 * halo) * alpha + 0.5);
                pixels[y * size + x] = (a << 24) | (r << 16) | (g << 8) | b;
            }
        }
        return CreateBitmap(size, size, pixels);
    }

    public void Dispose()
    {
        FlakeSprite.Dispose();
        Composition.Dispose();
        Context.Dispose();
        Factory.Dispose();
        Device.Dispose();
    }
}

/// <summary>
/// Transparent, click-through, always-on-top window covering one monitor.
/// Everything is drawn on the graphics card into a swap chain that the desktop compositor
/// shows directly, so no screen-sized bitmap is copied each frame.
/// Landed flakes build a snow pile along the bottom edge; a plow clears it when the
/// mouse enters the bottom strip of the monitor.
/// </summary>
internal sealed unsafe class SnowWindow : Form
{
    private struct Flake
    {
        public double X, Y, Radius, FallSpeed, SwayPhase, SwaySpeed, SwayAmount, Depth, Opacity;
    }

    // Flake count per 1920x1080 worth of screen area.
    private const double ReferenceArea = 1920.0 * 1080.0;

    // How much pile one landed flake adds, relative to its own area.
    private const double PileGain = 6.0;
    // Snow rests at up to this many pixels of height difference between neighbouring columns.
    private const double MaxSlope = 0.2;
    private const int RelaxSweeps = 4;
    // Base (96 DPI) sizes in pixels.
    private const double PlowZoneHeight = 50, PlowSpeed = 700;
    // The plow is drawn in a 132x64 design grid and shown at twice that size.
    private const int PlowDesignWidth = 132, PlowDesignHeight = 64;
    private const double PlowZoom = 2;
    // Gravity for snow dropping into the plow's tunnel once the truck has passed (96 DPI pixels per second squared).
    private const double TunnelGravity = 2500;
    // Where along the truck (design grid, from its rear) the hanging snow starts to drop:
    // the top of the heap on the truck bed.
    private const double PlowHeapTop = 33;
    // Snow may pile up to this share of the monitor height.
    private const double MaxPileShare = 0.5;
    // Landed snow is slightly see-through, so what lies under it can still be made out.
    private const double PileOpacity = 0.9;

    private readonly Random _random = new();
    private readonly Rectangle _bounds;
    private readonly Gpu _gpu;
    private Flake[] _flakes = Array.Empty<Flake>();
    private double _scale = 1;
    private IDXGISwapChain1? _swapChain;
    private ID2D1Bitmap1? _target, _pileBitmap, _plowBitmap;
    private IDCompositionTarget? _compositionTarget;
    private IDCompositionVisual? _visual;

    // All flakes are sent to the graphics card as one batch per frame.
    private ID2D1SpriteBatch? _flakeBatch;
    private RawRectF[] _flakeAreas = Array.Empty<RawRectF>();
    private Color4[] _flakeColors = Array.Empty<Color4>();

    // Snow depth in pixels for every pixel column.
    private readonly double[] _pile;
    private double _pileMax, _maxPile;

    // Empty space under the snow in each column: the tunnel the plow has just cut.
    // The snow above hangs there until the truck has driven past, then drops.
    private readonly double[] _tunnel;
    // Tunnel height when it was cut, and seconds the snow above has been falling (negative: still hanging).
    private readonly double[] _tunnelCut, _tunnelFallTime;
    private bool _anyTunnel;

    // The pile is drawn as one 1-pixel-wide sprite per column, cut from a vertical strip
    // that holds the snow colour by depth below the surface.
    private ID2D1SpriteBatch? _pileBatch;
    private RawRectF[] _pileAreas = Array.Empty<RawRectF>();
    private RawRect[] _pileSources = Array.Empty<RawRect>();
    private int _pileSprites, _layerRows;
    private bool _pileChanged;

    private int _plowWidth, _plowHeight;
    private bool _plowActive, _cursorInZone, _plowLeftSnowAbove;
    private double _plowX;
    private int _plowDirection = -1;

    public SnowWindow(Gpu gpu, Rectangle bounds, Density density, bool demo)
    {
        _gpu = gpu;
        _bounds = bounds;
        _pile = new double[bounds.Width];
        _tunnel = new double[bounds.Width];
        _tunnelCut = new double[bounds.Width];
        _tunnelFallTime = new double[bounds.Width];
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = bounds;

        CreateHandle();
        _scale = DeviceDpi / 96.0;
        _maxPile = bounds.Height * MaxPileShare;
        _layerRows = Math.Min(bounds.Height, (int)Math.Ceiling(_maxPile) + 2);
        _pileAreas = new RawRectF[bounds.Width];
        _pileSources = new RawRect[bounds.Width];
        CreateSurface();
        CreatePlowSprite();
        SetDensity(density);
        if (demo)
        {
            for (int x = 0; x < _pile.Length; x++)
                _pile[x] = bounds.Height * 0.2 + 10 * Math.Sin(x / 90.0) * _scale;
            _pileChanged = true;
        }
        Draw();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                        | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | Native.WS_EX_NOREDIRECTIONBITMAP;
            return cp;
        }
    }

    public void SetDensity(Density density)
    {
        int count = (int)(_bounds.Width * _bounds.Height / (ReferenceArea * _scale * _scale) * (int)density);
        var flakes = new Flake[count];
        for (int i = 0; i < count; i++)
            flakes[i] = NewFlake(_random.NextDouble() * _bounds.Height);
        _flakes = flakes;
        _flakeAreas = new RawRectF[count];
        _flakeColors = new Color4[count];
    }

    public void RaiseToTop() =>
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

    public void Advance(double now, double dt, Point cursor)
    {
        // Slowly shifting wind, in pixels per second.
        double wind = (Math.Sin(now * 0.13) * 18 + Math.Sin(now * 0.41) * 7) * _scale;
        double width = _bounds.Width, height = _bounds.Height;

        for (int i = 0; i < _flakes.Length; i++)
        {
            ref Flake f = ref _flakes[i];
            f.Y += f.FallSpeed * dt;
            f.X += (wind * (0.4 + f.Depth) + Math.Cos(f.SwayPhase + now * f.SwaySpeed) * f.SwayAmount) * dt;

            int column = Math.Clamp((int)f.X, 0, _pile.Length - 1);
            if (f.Y >= height - _pile[column] - _tunnel[column])
            {
                Settle(column, f.Radius);
                f = NewFlake(-f.Radius - 2);
            }
            if (f.X < -10) f.X += width + 20;
            else if (f.X > width + 10) f.X -= width + 20;
        }

        Relax();
        UpdatePlow(dt, cursor);
        CollapseTunnel(dt);
        Draw();
    }

    /// <summary>Adds a landed flake to the pile as a small smooth bump.</summary>
    private void Settle(int column, double radius)
    {
        double volume = Math.PI * radius * radius * PileGain;
        int half = Math.Max(8, (int)(radius * 12));
        double total = 0;
        for (int d = -half; d <= half; d++) total += 1 + Math.Cos(Math.PI * d / half);

        double maxPile = _maxPile;
        for (int d = -half; d <= half; d++)
        {
            int i = column + d;
            if (i < 0 || i >= _pile.Length) continue;
            double weight = (1 + Math.Cos(Math.PI * d / half)) / total;
            _pile[i] = Math.Min(maxPile, _pile[i] + volume * weight);
        }
        _pileChanged = true;
    }

    /// <summary>Lets snow slide sideways where the pile is steeper than it can rest.</summary>
    private void Relax()
    {
        // Several sweeps per frame in both directions, so fresh bumps flatten before the next ones land.
        for (int sweep = 0; sweep < RelaxSweeps; sweep++)
        {
            for (int i = _pile.Length - 2; i >= 0; i--) Slide(i);
            for (int i = 0; i < _pile.Length - 1; i++) Slide(i);
        }

        double max = 0;
        foreach (double depth in _pile)
        {
            if (depth > max) max = depth;
        }
        _pileMax = max;
    }

    private void Slide(int i)
    {
        // Snow that hangs over the tunnel or is still falling into it does not slide sideways.
        if (_tunnel[i] > 0 || _tunnel[i + 1] > 0) return;
        double difference = _pile[i] - _pile[i + 1];
        if (Math.Abs(difference) <= MaxSlope) return;
        double move = (Math.Abs(difference) - MaxSlope) / 2 * Math.Sign(difference);
        _pile[i] -= move;
        _pile[i + 1] += move;
        _pileChanged = true;
    }

    private double PlowFront => _plowDirection > 0 ? _plowX + _plowWidth : _plowX;

    private void UpdatePlow(double dt, Point cursor)
    {
        bool inZone = _bounds.Contains(cursor) && cursor.Y >= _bounds.Bottom - PlowZoneHeight * _scale;
        if (inZone && !_cursorInZone && !_plowActive && _pileMax > 1.5)
        {
            // Alternate the driving direction on every run.
            _plowDirection = -_plowDirection;
            _plowX = _plowDirection > 0 ? -_plowWidth : _bounds.Width;
            _plowActive = true;
            _plowLeftSnowAbove = false;
        }
        _cursorInZone = inZone;
        if (!_plowActive) return;

        double previousFront = PlowFront;
        _plowX += _plowDirection * PlowSpeed * _scale * dt;
        double front = PlowFront;

        // The plow cuts a tunnel as high as the truck; whatever was above stays hanging for now.
        double layer = _plowHeight;
        // Half-open column range, so the column on a frame boundary is not cut twice.
        int from = Math.Clamp((int)Math.Ceiling(Math.Min(previousFront, front)), 0, _pile.Length);
        int to = Math.Clamp((int)Math.Ceiling(Math.Max(previousFront, front)), 0, _pile.Length);
        for (int x = from; x < to; x++)
        {
            double removed = Math.Min(layer, _pile[x]);
            _pile[x] -= removed;
            _tunnel[x] = _tunnelCut[x] = _pile[x] > 0 ? removed : 0;
            _tunnelFallTime[x] = -1;
            if (_tunnel[x] > 0) _anyTunnel = _plowLeftSnowAbove = true;
        }
        _pileChanged = true;

        if (_plowDirection > 0 ? _plowX > _bounds.Width : _plowX + _plowWidth < 0)
        {
            // Off the far edge: turn around for another pass only if this pass drove through snow
            // deeper than the truck is high, so that snow dropped down behind it.
            if (_plowLeftSnowAbove)
            {
                _plowDirection = -_plowDirection;
                _plowX = _plowDirection > 0 ? -_plowWidth : _bounds.Width;
                _plowLeftSnowAbove = false;
            }
            else
            {
                _plowActive = false;
            }
        }
    }

    /// <summary>Lets the hanging snow drop into the tunnel wherever the truck is no longer underneath.</summary>
    private void CollapseTunnel(double dt)
    {
        if (!_anyTunnel) return;
        double gravity = TunnelGravity * _scale, speed = PlowSpeed * _scale;
        // The snow hangs from the blade back to the top of the heap on the truck bed.
        double heap = PlowHeapTop * PlowZoom * _scale;
        double truckLeft = !_plowActive ? double.MaxValue : _plowDirection > 0 ? _plowX + heap : _plowX;
        double truckRight = !_plowActive ? double.MinValue : _plowDirection > 0 ? _plowX + _plowWidth : _plowX + _plowWidth - heap;

        bool any = false;
        for (int x = 0; x < _tunnel.Length; x++)
        {
            if (_tunnel[x] <= 0) continue;
            any = true;
            if (x >= truckLeft && x <= truckRight) continue; // the front of the truck is still underneath

            if (_tunnelFallTime[x] < 0)
            {
                // Start the fall at the moment the heap's top passed this column, not at the
                // start of the frame, so neighbouring columns drop as a smooth curve rather than in steps.
                double behind = _plowActive ? (_plowDirection > 0 ? truckLeft - x : x - truckRight) : 0;
                _tunnelFallTime[x] = Math.Clamp(behind / speed, 0, dt);
            }
            else
            {
                _tunnelFallTime[x] += dt;
            }
            double fallen = 0.5 * gravity * _tunnelFallTime[x] * _tunnelFallTime[x];
            _tunnel[x] = Math.Max(0, _tunnelCut[x] - fallen);
        }
        _anyTunnel = any;
        _pileChanged = true;
    }

    /// <summary>Draws the plow truck once, facing right, into a premultiplied pixel buffer.</summary>
    private void CreatePlowSprite()
    {
        _plowWidth = (int)Math.Ceiling(PlowDesignWidth * PlowZoom * _scale);
        _plowHeight = (int)Math.Ceiling(PlowDesignHeight * PlowZoom * _scale);
        using var bitmap = new Bitmap(_plowWidth, _plowHeight, GdiPixelFormat.Format32bppPArgb);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform((float)(PlowZoom * _scale), (float)(PlowZoom * _scale));

            using var orange = new SolidBrush(Color.FromArgb(240, 130, 20));
            using var darkOrange = new SolidBrush(Color.FromArgb(205, 95, 10));
            using var steel = new SolidBrush(Color.FromArgb(70, 76, 86));
            using var glass = new SolidBrush(Color.FromArgb(170, 215, 245));
            using var amber = new SolidBrush(Color.FromArgb(255, 200, 40));
            using var snow = new SolidBrush(Color.FromArgb(250, 252, 255));
            using var tyre = new SolidBrush(Color.FromArgb(25, 25, 28));
            using var hub = new SolidBrush(Color.FromArgb(170, 175, 185));
            using var blade = new SolidBrush(Color.FromArgb(215, 60, 45));
            using var outline = new System.Drawing.Pen(Color.FromArgb(60, 30, 20), 1.5f);

            g.FillEllipse(snow, 8, 4, 50, 22);                 // load of snow in the box
            g.FillRectangle(orange, 6, 14, 54, 30);            // dump box
            g.FillRectangle(darkOrange, 6, 38, 54, 6);
            g.FillRectangle(amber, 74, 3, 9, 6);               // beacon
            g.FillRectangle(orange, 62, 9, 34, 35);            // cab
            g.FillRectangle(glass, 74, 14, 18, 14);            // window
            g.FillRectangle(orange, 96, 26, 10, 18);           // hood
            g.FillRectangle(steel, 4, 44, 104, 8);             // chassis
            g.FillRectangle(steel, 104, 46, 12, 5);            // blade arm
            g.FillEllipse(tyre, 12, 42, 22, 22);
            g.FillEllipse(hub, 19, 49, 8, 8);
            g.FillEllipse(tyre, 72, 42, 22, 22);
            g.FillEllipse(hub, 79, 49, 8, 8);

            PointF[] bladeShape = { new(113, 18), new(121, 18), new(131, 63), new(109, 63), new(114, 44) };
            g.FillPolygon(blade, bladeShape);
            g.DrawPolygon(outline, bladeShape);
        }

        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, _plowWidth, _plowHeight), ImageLockMode.ReadOnly, GdiPixelFormat.Format32bppPArgb);
        var pixels = new uint[_plowWidth * _plowHeight];
        for (int y = 0; y < _plowHeight; y++)
            new Span<uint>((byte*)data.Scan0 + y * data.Stride, _plowWidth).CopyTo(pixels.AsSpan(y * _plowWidth));
        bitmap.UnlockBits(data);
        _plowBitmap = _gpu.CreateBitmap(_plowWidth, _plowHeight, pixels);
    }

    private Flake NewFlake(double y)
    {
        // Depth 0 = far away (small, slow, faint), 1 = close (large, fast, bright).
        double depth = Math.Pow(_random.NextDouble(), 1.6);
        return new Flake
        {
            X = _random.NextDouble() * _bounds.Width,
            Y = y,
            Depth = depth,
            Radius = (1.6 + depth * 4.4) * _scale,
            FallSpeed = (25 + depth * 70 + _random.NextDouble() * 15) * _scale,
            SwayPhase = _random.NextDouble() * Math.PI * 2,
            SwaySpeed = 0.5 + _random.NextDouble() * 1.2,
            SwayAmount = (8 + _random.NextDouble() * 22) * _scale,
            Opacity = 0.45 + depth * 0.55,
        };
    }

    private void CreateSurface()
    {
        Native.SetLayeredWindowAttributes(Handle, 0, 255, Native.LWA_ALPHA);

        var description = new SwapChainDescription1
        {
            Width = (uint)_bounds.Width,
            Height = (uint)_bounds.Height,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
        };
        _swapChain = _gpu.Factory.CreateSwapChainForComposition(_gpu.Device, description);
        using (IDXGISurface surface = _swapChain.GetBuffer<IDXGISurface>(0))
        {
            _target = _gpu.Context.CreateBitmapFromDxgiSurface(surface,
                new BitmapProperties1(Gpu.PixelFormat, 96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw));
        }
        _pileBitmap = CreatePileStrip();
        _pileBatch = _gpu.Context.CreateSpriteBatch();
        _flakeBatch = _gpu.Context.CreateSpriteBatch();

        _gpu.Composition.CreateTargetForHwnd(Handle, true, out _compositionTarget).CheckError();
        _gpu.Composition.CreateVisual(out _visual).CheckError();
        _visual!.SetContent(_swapChain);
        _compositionTarget!.SetRoot(_visual);
        _gpu.Composition.Commit();
    }

    private void Draw()
    {
        int width = _bounds.Width, height = _bounds.Height;
        UpdatePileBatch(height);

        ID2D1DeviceContext3 context = _gpu.Context;
        context.Target = _target;
        context.BeginDraw();
        context.Clear(new Color4(0, 0, 0, 0));

        if (_pileSprites > 0)
            context.DrawSpriteBatch(_pileBatch!, 0, (uint)_pileSprites, _pileBitmap!, BitmapInterpolationMode.Linear, SpriteOptions.None);

        if (_plowActive)
        {
            float left = (float)Math.Round(_plowX), top = height - _plowHeight;
            // The sprite faces right; mirror it around its own centre when driving left.
            if (_plowDirection < 0)
                context.Transform = Matrix3x2.CreateScale(-1, 1, new Vector2(left + _plowWidth / 2f, 0));
            context.DrawBitmap(_plowBitmap!, new RawRectF(left, top, left + _plowWidth, top + _plowHeight), 1f,
                BitmapInterpolationMode.NearestNeighbor, null);
            context.Transform = Matrix3x2.Identity;
        }

        int count = _flakes.Length;
        if (count > 0)
        {
            for (int i = 0; i < count; i++)
            {
                ref readonly Flake f = ref _flakes[i];
                _flakeAreas[i] = new RawRectF((float)(f.X - f.Radius), (float)(f.Y - f.Radius), (float)(f.X + f.Radius), (float)(f.Y + f.Radius));
                _flakeColors[i] = new Color4(1, 1, 1, (float)f.Opacity);
            }
            _flakeBatch!.Clear();
            _flakeBatch.AddSprites((uint)count, _flakeAreas, null, _flakeColors, null,
                (uint)sizeof(RawRectF), (uint)sizeof(RawRect), (uint)sizeof(Color4), (uint)sizeof(Matrix3x2));
            context.DrawSpriteBatch(_flakeBatch, 0, (uint)count, _gpu.FlakeSprite, BitmapInterpolationMode.Linear, SpriteOptions.None);
        }

        context.EndDraw().CheckError();
        context.Target = null;
        _swapChain!.Present(0, PresentFlags.None).CheckError();
    }

    /// <summary>Snow colour by depth below the surface: soft top edge, slightly bluer further down.</summary>
    private ID2D1Bitmap1 CreatePileStrip()
    {
        double shadeDepth = 40 * _scale;
        var pixels = new uint[_layerRows];
        for (int y = 0; y < _layerRows; y++)
        {
            double alpha = y == 0 ? PileOpacity * 0.55 : PileOpacity;
            double shade = Math.Clamp(y / shadeDepth, 0, 1);
            uint a = (uint)(alpha * 255 + 0.5);
            uint r = (uint)((250 - 28 * shade) * alpha + 0.5);
            uint g = (uint)((252 - 18 * shade) * alpha + 0.5);
            uint b = (uint)(255 * alpha + 0.5);
            pixels[y] = (a << 24) | (r << 16) | (g << 8) | b;
        }
        return _gpu.CreateBitmap(1, _layerRows, pixels);
    }

    /// <summary>Rebuilds the pile's column sprites, but only when the pile has changed.</summary>
    private void UpdatePileBatch(int height)
    {
        if (!_pileChanged) return;
        _pileChanged = false;

        int count = 0;
        for (int x = 0; x < _pile.Length; x++)
        {
            double depth = _pile[x];
            if (depth < 0.05) continue;
            float bottom = (float)(height - _tunnel[x]);
            _pileAreas[count] = new RawRectF(x, (float)(bottom - depth), x + 1, bottom);
            _pileSources[count] = new RawRect(0, 0, 1, Math.Min(_layerRows, (int)Math.Ceiling(depth)));
            count++;
        }
        _pileSprites = count;
        _pileBatch!.Clear();
        if (count > 0)
        {
            _pileBatch.AddSprites((uint)count, _pileAreas, _pileSources, null, null,
                (uint)sizeof(RawRectF), (uint)sizeof(RawRect), (uint)sizeof(Color4), (uint)sizeof(Matrix3x2));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _flakeBatch?.Dispose();
            _pileBatch?.Dispose();
            _visual?.Dispose();
            _compositionTarget?.Dispose();
            _target?.Dispose();
            _pileBitmap?.Dispose();
            _plowBitmap?.Dispose();
            _swapChain?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class Native
{
    public const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                     WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
    public const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    public const uint LWA_ALPHA = 0x2;
    public static readonly IntPtr HWND_TOPMOST = new(-1);

    public const int QUNS_NOT_PRESENT = 1, QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4;

    [DllImport("shell32.dll")]
    public static extern int SHQueryUserNotificationState(out int state);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int maxCount);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
}
