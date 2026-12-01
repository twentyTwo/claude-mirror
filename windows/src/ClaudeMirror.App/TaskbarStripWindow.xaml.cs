using ClaudeMirror.App.Services;
using ClaudeMirror.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace ClaudeMirror.App;

/// <summary>
/// Text-in-the-taskbar overlay: a frameless topmost chip drawn over the primary
/// taskbar just left of the tray. Two lines, "5h 17% 2h 05m" over "7d 75% 3d 4h":
/// percent used in pressure colors and the time left until each window resets.
/// Windows 11 has no third-party taskbar API, so this uses the TrafficMonitor
/// technique: a tool window (invisible to the taskbar and Alt+Tab) that never
/// activates and periodically re-asserts its z-order above the shell taskbar.
/// </summary>
public sealed partial class TaskbarStripWindow : Window
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(5);

    /// <summary>Chip colors for one taskbar mode; the state colors are text-grade (4.5:1 or better on the chip).</summary>
    private sealed record StripPalette(
        SolidColorBrush Background, SolidColorBrush Label,
        SolidColorBrush Ok, SolidColorBrush Warning, SolidColorBrush High, SolidColorBrush Dim);

    // Dark: brighter variants of the icon palette (UsageIconFactory.StateColor), whose dark
    // saturated colors fall under 4.5:1 as small text on the near-black chip; these sit at 6-10:1.
    private static readonly StripPalette DarkPalette = new(
        Brush(0xE6, 0x1C1C1C), Brush(0xCC, 0xFFFFFF),
        Brush(0xFF, 0x4CC38A), Brush(0xFF, 0xF5A623), Brush(0xFF, 0xFF6B5E), Brush(0xB3, 0xFFFFFF));

    // Light: a near-white chip on the light taskbar with the light theme's text-grade status colors.
    private static readonly StripPalette LightPalette = new(
        Brush(0xF2, 0xF9F9F9), Brush(0xCC, 0x000000),
        Brush(0xFF, 0x0E6B3C), Brush(0xFF, 0x7A5200), Brush(0xFF, 0xA3221A), Brush(0x9E, 0x000000));

    private readonly IntPtr _hwnd;
    private StripPalette _palette = DarkPalette;
    private UsagePressure? _lastPressure;
    private readonly DispatcherTimer _keepAlive;
    private string? _lastKey;
    private Windows.Graphics.RectInt32 _lastBounds;
    private bool _hasBounds;

    public TaskbarStripWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.IsAlwaysOnTop = true;

        // Borderless via raw styles, NOT OverlappedPresenter.SetBorderAndTitleBar:
        // the presenter call leaves the XAML island content-sized instead of filling
        // the window (white window background bleeding in around the content).
        var style = PInvoke.GetWindowLongPtr(_hwnd, PInvoke.GWL_STYLE).ToInt64();
        PInvoke.SetWindowLongPtr(_hwnd, PInvoke.GWL_STYLE, new IntPtr(
            style & ~(PInvoke.WS_CAPTION | PInvoke.WS_THICKFRAME | PInvoke.WS_MINIMIZEBOX | PInvoke.WS_MAXIMIZEBOX)));

        // Tool window keeps the strip out of the taskbar and Alt+Tab; NoActivate keeps
        // plain clicks from stealing focus. WinUI's out-of-window popups (MenuFlyout)
        // render but never receive input on a window like this, so the context menu
        // is a native Win32 menu instead (ShowContextMenu).
        var exStyle = PInvoke.GetWindowLongPtr(_hwnd, PInvoke.GWL_EXSTYLE).ToInt64();
        PInvoke.SetWindowLongPtr(_hwnd, PInvoke.GWL_EXSTYLE,
            new IntPtr(exStyle | PInvoke.WS_EX_TOOLWINDOW | PInvoke.WS_EX_NOACTIVATE));

        // Crisp rectangle sitting on the taskbar: no DWM rounding and none of the
        // 1px Win11 window outline (which reads as a white border on a dark chip).
        var corner = PInvoke.DWMWCP_DONOTROUND;
        PInvoke.DwmSetWindowAttribute(_hwnd, PInvoke.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        var noBorder = PInvoke.DWMWA_COLOR_NONE;
        PInvoke.DwmSetWindowAttribute(_hwnd, PInvoke.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));

        ApplyTaskbarTheme();
        PlaceOnTaskbar();
        AppWindow.Show();

        // The first sizing lands before the XAML island is loaded (the island then
        // keeps its content-sized 16px height, exposing the white window background).
        // Re-apply once the content tree is live so the island stretches to the window.
        Root.Loaded += (_, _) =>
        {
            _hasBounds = false;
            PlaceOnTaskbar();
        };

        _keepAlive = new DispatcherTimer { Interval = KeepAliveInterval };
        _keepAlive.Tick += (_, _) =>
        {
            // The shell taskbar re-asserts its own z-order (explorer restart, fullscreen
            // apps, Win+D) and can move/resize; re-claim topmost and re-dock.
            PlaceOnTaskbar();
            ApplyTaskbarTheme();
            // The time left counts down between data refreshes.
            if (_lastPressure is { } p) Render(p);
        };
        _keepAlive.Start();
    }

    public void Update(UsagePressure pressure)
    {
        _lastPressure = pressure;
        Render(pressure);
    }

    private void Render(UsagePressure pressure)
    {
        var now = DateTimeOffset.Now;
        // The chip redraws every few seconds between refreshes; a reset can pass in between.
        pressure = pressure.AsOf(now);
        int? fivePct = pressure.FiveHourFraction is { } f ? (int)Math.Round(f * 100) : null;
        int? sevenPct = pressure.WeeklyFraction is { } w ? (int)Math.Round(w * 100) : null;
        var fiveLeft = fivePct is null ? "" : LimitText.Left(pressure.FiveHourResetsAt, now);
        var sevenLeft = sevenPct is null ? "" : LimitText.Left(pressure.WeeklyResetsAt, now);

        var key = $"{fivePct}|{fiveLeft}|{sevenPct}|{sevenLeft}|{pressure.State}";
        if (key == _lastKey) return;
        _lastKey = key;

        FiveValue.Text = fivePct is { } fp ? $"{fp}%" : "--";
        FiveValue.Foreground = BrushFor(fivePct is null ? null : UsageIconFactory.StateForFraction(pressure.FiveHourFraction!.Value));
        FiveLeft.Text = fiveLeft;
        SevenValue.Text = sevenPct is { } sp ? $"{sp}%" : "--";
        SevenValue.Foreground = BrushFor(sevenPct is null ? null : UsageIconFactory.StateForFraction(pressure.WeeklyFraction!.Value));
        SevenLeft.Text = sevenLeft;
        Underline.Background = BrushFor(pressure.State);

        var details = LimitText.ToolTip(pressure, now);
        ToolTipService.SetToolTip(Root, (details.Length > 0 ? details + "\n" : "") + "Click to open, right-click for menu");
    }

    private SolidColorBrush BrushFor(UsagePressureState? state) => state switch
    {
        UsagePressureState.High => _palette.High,
        UsagePressureState.Warning => _palette.Warning,
        UsagePressureState.Ok => _palette.Ok,
        _ => _palette.Dim,
    };

    /// <summary>Matches the chip to the taskbar's light/dark mode; checked on the keep-alive tick so a switch lands within seconds.</summary>
    private void ApplyTaskbarTheme()
    {
        var palette = TaskbarInfo.IsLight() ? LightPalette : DarkPalette;
        if (ReferenceEquals(palette, _palette) && Root.Background is not null) return;
        _palette = palette;
        Root.Background = palette.Background;
        FiveLabel.Foreground = SevenLabel.Foreground = palette.Label;
        FiveLeft.Foreground = SevenLeft.Foreground = palette.Dim;
        _lastKey = null;
        if (_lastPressure is { } p) Update(p);
        else
        {
            FiveValue.Foreground = SevenValue.Foreground = palette.Dim;
            Underline.Background = palette.Dim;
        }
    }

    private static SolidColorBrush Brush(byte alpha, uint rgb) =>
        new(Windows.UI.Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    /// <summary>Centers the chip inside the taskbar, docking its right edge to the tray.</summary>
    private void PlaceOnTaskbar()
    {
        var dpi = PInvoke.GetDpiForWindow(_hwnd);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        var margin = (int)Math.Round(8 * scale);
        // Two lines of text need most of the taskbar's height: 40 of 48 px, like a taskbar button.
        var verticalMargin = (int)Math.Round(4 * scale);

        const int widthEffective = 136;
        int width = (int)Math.Round(widthEffective * scale);
        int height;
        int top;
        int left;

        if (TaskbarInfo.TryGetTaskbarRect(out var tb))
        {
            height = Math.Max(24, (tb.Bottom - tb.Top) - 2 * verticalMargin);
            top = tb.Top + ((tb.Bottom - tb.Top) - height) / 2;
            left = TaskbarInfo.TryGetTrayRect(out var tray) && tray.Left - width - margin >= tb.Left
                ? tray.Left - width - margin
                : tb.Right - width - 2 * margin;
        }
        else
        {
            // No taskbar answer: park at the bottom-right of the primary work area.
            var work = DisplayArea.Primary.WorkArea;
            height = (int)Math.Round(40 * scale);
            top = work.Y + work.Height - height - margin;
            left = work.X + work.Width - width - margin;
        }

        var bounds = new Windows.Graphics.RectInt32(left, top, width, height);
        if (!_hasBounds || bounds.X != _lastBounds.X || bounds.Y != _lastBounds.Y
            || bounds.Width != _lastBounds.Width || bounds.Height != _lastBounds.Height)
        {
            // Resize through AppWindow, never raw SetWindowPos: the XAML content
            // island only tracks WinUI-driven changes — a raw resize leaves it
            // floating inside the window, exposing the white window background.
            AppWindow.MoveAndResize(bounds);
            _lastBounds = bounds;
            _hasBounds = true;
        }

        PInvoke.SetWindowPos(_hwnd, PInvoke.HWND_TOPMOST, 0, 0, 0, 0,
            PInvoke.SWP_NOACTIVATE | PInvoke.SWP_NOMOVE | PInvoke.SWP_NOSIZE);
    }

    private void OnRootTapped(object sender, TappedRoutedEventArgs e) => OpenMainWindow();

    private void OnRootRightTapped(object sender, RightTappedRoutedEventArgs e) => ShowContextMenu();

    /// <summary>Native Win32 context menu (modal TrackPopupMenu loop on the UI thread).</summary>
    private void ShowContextMenu()
    {
        var menu = PInvoke.CreatePopupMenu();
        PInvoke.AppendMenu(menu, PInvoke.MF_STRING, (UIntPtr)1, "Open Claude Mirror");
        PInvoke.AppendMenu(menu, PInvoke.MF_SEPARATOR, UIntPtr.Zero, null);
        PInvoke.AppendMenu(menu, PInvoke.MF_STRING, (UIntPtr)2, "Exit");

        try
        {
            PInvoke.GetCursorPos(out var pt);
            // A modal menu on a NoActivate window needs programmatic foreground
            // (permitted by the style) so it can dismiss on an outside click.
            PInvoke.SetForegroundWindow(_hwnd);
            var cmd = PInvoke.TrackPopupMenu(menu,
                PInvoke.TPM_RETURNCMD | PInvoke.TPM_RIGHTBUTTON | PInvoke.TPM_BOTTOMALIGN,
                pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PInvoke.PostMessage(_hwnd, PInvoke.WM_NULL, UIntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case 1: OpenMainWindow(); break;
                case 2: App.BeginExit(); break;
            }
        }
        finally
        {
            PInvoke.DestroyMenu(menu);
        }
    }

    private static void OpenMainWindow()
    {
        if (App.MainWindow is not { } main) return;
        if (main.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        main.AppWindow.Show();
        main.Activate();
    }
}
