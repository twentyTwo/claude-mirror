using System.Runtime.InteropServices;
using ClaudeLens.Core;

namespace ClaudeLens.App.Services;

internal enum TbpFlag : uint
{
    NoProgress = 0,
    Indeterminate = 1,
    Normal = 2,
    Error = 8,
    Paused = 4,
}

[ComImport]
[Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ITaskbarList3
{
    // ITaskbarList
    void HrInit();
    void AddTab(IntPtr hwnd);
    void DeleteTab(IntPtr hwnd);
    void ActivateTab(IntPtr hwnd);
    void SetActiveAlt(IntPtr hwnd);
    // ITaskbarList2
    void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
    // ITaskbarList3 — every slot up to the ones we call; unused ones keep IntPtr placeholders.
    void SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
    void SetProgressState(IntPtr hwnd, TbpFlag tbpFlags);
    void RegisterTab(IntPtr hwndTab, IntPtr hwndMDI);
    void UnregisterTab(IntPtr hwndTab);
    void SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
    void SetTabActive(IntPtr hwndTab, IntPtr hwndMDIActive, [MarshalAs(UnmanagedType.Bool)] bool fSetActive);
    void ThumbBarAddButtons(IntPtr hwnd, uint cButtons, IntPtr pButtons);
    void ThumbBarSetButtons(IntPtr hwnd, uint cButtons, IntPtr pButtons);
    void ThumbBarSetImageList(IntPtr hwnd, IntPtr himl);
    void SetOverlayIcon(IntPtr hwnd, IntPtr hIcon, [MarshalAs(UnmanagedType.LPWStr)] string? pszDescription);
}

[ComImport]
[Guid("56fdf344-fd6d-11d0-958a-006097c9a090")]
internal class TaskbarList { }

/// <summary>
/// Draws the usage indicator directly on the Windows taskbar button:
/// the progress bar carries the 5-hour limit (green under 70% of budget,
/// yellow to 90%, red beyond), the corner badge carries the weekly percent,
/// so both limits are visible at a glance. The live rate-limit percentage
/// Claude Code shows in /usage is server-side; these come from its local cache.
/// </summary>
internal sealed class TaskbarProgressService : IDisposable
{
    private ITaskbarList3? _taskbar;
    private IntPtr _hwnd;
    private IntPtr _lastOverlayIcon = IntPtr.Zero;
    private string? _lastOverlayKey;

    public void Bind(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _taskbar = (ITaskbarList3)new TaskbarList();
        _taskbar.HrInit();
    }

    public void Update(UsagePressure pressure)
    {
        if (_taskbar is null) return;

        double? fraction = pressure.FiveHourFraction ?? pressure.WeeklyFraction;

        if (fraction is null)
        {
            _taskbar.SetProgressState(_hwnd, TbpFlag.NoProgress);
            SetOverlay(null);
            return;
        }

        var state = pressure.State switch
        {
            UsagePressureState.High => TbpFlag.Error,
            UsagePressureState.Warning => TbpFlag.Paused,
            _ => TbpFlag.Normal,
        };
        _taskbar.SetProgressValue(_hwnd, (ulong)(fraction * 1000), 1000);
        _taskbar.SetProgressState(_hwnd, state);

        // The badge carries both windows as mini bars; the main bar highlights
        // the driving limit.
        if (pressure.FiveHourFraction is not null)
        {
            var fivePct = (int)Math.Round(pressure.FiveHourFraction.Value * 100);
            int? sevenPct = pressure.WeeklyFraction is { } w ? (int)Math.Round(w * 100) : null;
            SetOverlay(new OverlayData(
                fivePct,
                StateForFraction(pressure.FiveHourFraction.Value),
                sevenPct,
                sevenPct is null ? null : StateForFraction(pressure.WeeklyFraction!.Value)));
        }
        else
        {
            SetOverlay(null);
        }
    }

    private sealed record OverlayData(int FivePercent, UsagePressureState FiveState, int? SevenPercent, UsagePressureState? SevenState);

    private static UsagePressureState StateForFraction(double fraction) => fraction switch
    {
        >= UsagePressure.HighThreshold => UsagePressureState.High,
        >= UsagePressure.WarningThreshold => UsagePressureState.Warning,
        _ => UsagePressureState.Ok,
    };

    private void SetOverlay(OverlayData? data)
    {
        if (_taskbar is null) return;

        var key = data is null ? null
            : $"{data.FivePercent}|{data.FiveState}|{data.SevenPercent}|{data.SevenState}";
        if (key == _lastOverlayKey) return;

        if (_lastOverlayIcon != IntPtr.Zero)
        {
            PInvoke.DestroyIcon(_lastOverlayIcon);
            _lastOverlayIcon = IntPtr.Zero;
        }

        if (key is null)
        {
            _taskbar.SetOverlayIcon(_hwnd, IntPtr.Zero, null);
            _lastOverlayKey = null;
            return;
        }

        var d = data!;
        var icon = OverlayIconFactory.Create(d.FivePercent, d.FiveState, d.SevenPercent, d.SevenState);
        var description = d.SevenPercent is { } sp
            ? $"5h limit: {d.FivePercent}% · 7d limit: {sp}%"
            : $"5h limit: {d.FivePercent}%";
        _taskbar.SetOverlayIcon(_hwnd, icon, description);
        _lastOverlayIcon = icon;
        _lastOverlayKey = key;
    }

    public void Clear()
    {
        if (_taskbar is null) return;
        _taskbar.SetProgressState(_hwnd, TbpFlag.NoProgress);
        SetOverlay(null);
    }

    public void Dispose()
    {
        if (_lastOverlayIcon != IntPtr.Zero) PInvoke.DestroyIcon(_lastOverlayIcon);
        _lastOverlayIcon = IntPtr.Zero;
    }
}

internal static partial class PInvoke
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyIcon(IntPtr hIcon);
}

/// <summary>
/// Renders the taskbar corner badge: a dark chip with one row per limit window
/// ("5h", "7d"), each a mini progress bar filled to the window's percent and
/// colored by its own pressure. Bars are filled rectangles so they stay legible
/// at the small taskbar overlay size where text would not.
/// </summary>
internal static class OverlayIconFactory
{
    private static System.Drawing.Color StateColor(UsagePressureState state) => state switch
    {
        UsagePressureState.High => System.Drawing.Color.FromArgb(0xC4, 0x2B, 0x1C),
        UsagePressureState.Warning => System.Drawing.Color.FromArgb(0xB4, 0x82, 0x00),
        _ => System.Drawing.Color.FromArgb(0x1B, 0x7F, 0x4D),
    };

    internal static IntPtr Create(int fivePercent, UsagePressureState fiveState, int? sevenPercent, UsagePressureState? sevenState)
    {
        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            // Dark chip so the colored bars read on both light and dark taskbars.
            using var path = new System.Drawing.Drawing2D.GraphicsPath();
            var rect = new System.Drawing.Rectangle(0, 0, 31, 31);
            const int r = 7;
            path.AddArc(rect.X, rect.Y, r * 2, r * 2, 180, 90);
            path.AddArc(rect.Right - r * 2, rect.Y, r * 2, r * 2, 270, 90);
            path.AddArc(rect.Right - r * 2, rect.Bottom - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(rect.X, rect.Bottom - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using (var bg = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0xE0, 0x1C, 0x1C, 0x1C)))
            {
                g.FillPath(bg, path);
            }

            var single = sevenPercent is null;
            DrawRow(g, "5h", fivePercent, StateColor(fiveState), single ? 12 : 3, single ? 26 : 13);
            if (sevenPercent is { } sp && sevenState is { } ss)
                DrawRow(g, "7d", sp, StateColor(ss), 3, 18);
        }
        return bmp.GetHicon();
    }

    private static void DrawRow(System.Drawing.Graphics g, string label, int percent, System.Drawing.Color fillColor, int y, int barY)
    {
        using var labelFont = new System.Drawing.Font("Segoe UI", 8f, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
        using var fg = new System.Drawing.SolidBrush(System.Drawing.Color.White);
        g.DrawString(label, labelFont, fg, 3f, y);

        // Track from x=13 to x=29 (16px wide), 4px tall bar.
        using var track = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF));
        g.FillRectangle(track, 13, barY, 16, 4);
        var fillWidth = (int)Math.Round(16 * Math.Clamp(percent, 0, 100) / 100.0);
        if (fillWidth > 0)
        {
            using var bar = new System.Drawing.SolidBrush(fillColor);
            g.FillRectangle(bar, 13, barY, fillWidth, 4);
        }
    }
}
