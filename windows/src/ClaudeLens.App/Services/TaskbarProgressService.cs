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
            SetOverlay(null, null, null);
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

        // The badge shows the limit that is NOT on the bar: the weekly percent
        // when the bar carries the 5-hour window. Otherwise the badge is cleared.
        if (pressure.FiveHourFraction is not null && pressure.WeeklyFraction is not null)
        {
            var pct = (int)Math.Round(pressure.WeeklyFraction.Value * 100);
            SetOverlay("7d", pct, StateForFraction(pressure.WeeklyFraction.Value));
        }
        else
        {
            SetOverlay(null, null, null);
        }
    }

    private static UsagePressureState StateForFraction(double fraction) => fraction switch
    {
        >= UsagePressure.HighThreshold => UsagePressureState.High,
        >= UsagePressure.WarningThreshold => UsagePressureState.Warning,
        _ => UsagePressureState.Ok,
    };

    private void SetOverlay(string? label, int? percent, UsagePressureState? state)
    {
        if (_taskbar is null) return;

        var key = label is null || percent is null ? null : $"{label}|{percent}|{state}";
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

        var icon = OverlayIconFactory.Create(label!, percent!.Value, state ?? UsagePressureState.Ok);
        _taskbar.SetOverlayIcon(_hwnd, icon, $"{label} limit: {percent}%");
        _lastOverlayIcon = icon;
        _lastOverlayKey = key;
    }

    public void Clear()
    {
        if (_taskbar is null) return;
        _taskbar.SetProgressState(_hwnd, TbpFlag.NoProgress);
        SetOverlay(null, null, null);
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

/// <summary>Renders the small round badge (label like "7d" + percent) into an HICON.</summary>
internal static class OverlayIconFactory
{
    internal static IntPtr Create(string label, int percent, UsagePressureState state)
    {
        var back = state switch
        {
            UsagePressureState.High => System.Drawing.Color.FromArgb(0xC4, 0x2B, 0x1C),
            UsagePressureState.Warning => System.Drawing.Color.FromArgb(0xB4, 0x82, 0x00),
            _ => System.Drawing.Color.FromArgb(0x1B, 0x7F, 0x4D),
        };

        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (var bg = new System.Drawing.SolidBrush(back))
            {
                g.FillEllipse(bg, 0, 0, 31, 31);
            }
            using var fg = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            using var labelFont = new System.Drawing.Font("Segoe UI", 8.5f, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
            using var pctFont = new System.Drawing.Font("Segoe UI", 13f, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
            var labelText = label.ToUpperInvariant();
            var labelSize = g.MeasureString(labelText, labelFont);
            var pctText = $"{percent}%";
            var pctSize = g.MeasureString(pctText, pctFont);
            g.DrawString(labelText, labelFont, fg, (32 - labelSize.Width) / 2f, 1f);
            g.DrawString(pctText, pctFont, fg, (32 - pctSize.Width) / 2f, 12f);
        }
        return bmp.GetHicon();
    }
}
