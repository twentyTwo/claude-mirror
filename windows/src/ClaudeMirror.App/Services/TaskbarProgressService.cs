using System.Runtime.InteropServices;
using ClaudeMirror.Core;

namespace ClaudeMirror.App.Services;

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
    // ITaskbarList3 (only the slots up to the ones we call need declaring)
    void SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
    void SetProgressState(IntPtr hwnd, TbpFlag tbpFlags);
}

[ComImport]
[Guid("56fdf344-fd6d-11d0-958a-006097c9a090")]
internal class TaskbarList { }

/// <summary>
/// Draws the progress indicator on the taskbar button: the native progress bar
/// highlights the driving limit (green under 70%, yellow to 90%, red beyond).
/// The live per-window bars are carried by the window icon itself, rendered by
/// <see cref="UsageIconFactory"/> and applied by MainWindow.
/// </summary>
internal sealed class TaskbarProgressService : IDisposable
{
    private ITaskbarList3? _taskbar;
    private IntPtr _hwnd;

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
    }

    public void Clear() => _taskbar?.SetProgressState(_hwnd, TbpFlag.NoProgress);

    public void Dispose()
    {
        // Nothing held; kept for symmetric lifetime handling.
    }
}

internal static partial class PInvoke
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyIcon(IntPtr hIcon);
}

/// <summary>
/// Renders the dynamic taskbar/window icon: a dark rounded chip with one row per
/// limit window ("5h", "7d"), each a mini progress bar filled to the window's live
/// percent and colored by its own pressure. The icon is regenerated whenever the
/// limits change, so the taskbar icon IS the live indicator.
/// </summary>
internal static class UsageIconFactory
{
    internal static System.Drawing.Color StateColor(UsagePressureState state) => state switch
    {
        UsagePressureState.High => System.Drawing.Color.FromArgb(0xC4, 0x2B, 0x1C),
        UsagePressureState.Warning => System.Drawing.Color.FromArgb(0xB4, 0x82, 0x00),
        _ => System.Drawing.Color.FromArgb(0x1B, 0x7F, 0x4D),
    };

    internal static UsagePressureState StateForFraction(double fraction) => fraction switch
    {
        >= UsagePressure.HighThreshold => UsagePressureState.High,
        >= UsagePressure.WarningThreshold => UsagePressureState.Warning,
        _ => UsagePressureState.Ok,
    };

    /// <summary>Rows are rendered top-to-bottom for whichever windows have data.</summary>
    internal static IntPtr Create(int? fivePercent, UsagePressureState? fiveState, int? sevenPercent, UsagePressureState? sevenState)
    {
        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using var path = new System.Drawing.Drawing2D.GraphicsPath();
            var rect = new System.Drawing.Rectangle(0, 0, 31, 31);
            const int r = 7;
            path.AddArc(rect.X, rect.Y, r * 2, r * 2, 180, 90);
            path.AddArc(rect.Right - r * 2, rect.Y, r * 2, r * 2, 270, 90);
            path.AddArc(rect.Right - r * 2, rect.Bottom - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(rect.X, rect.Bottom - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using (var bg = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1C)))
            {
                g.FillPath(bg, path);
            }
            // Outline keeps the chip visible on dark taskbars.
            using (var outline = new System.Drawing.Pen(System.Drawing.Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF), 1.4f))
            {
                g.DrawPath(outline, path);
            }

            var rows = new List<(string Label, int Percent, UsagePressureState State)>(2);
            if (fivePercent is { } fp && fiveState is { } fs) rows.Add(("5h", fp, fs));
            if (sevenPercent is { } sp && sevenState is { } ss) rows.Add(("7d", sp, ss));

            var single = rows.Count == 1;
            for (var i = 0; i < rows.Count; i++)
            {
                var (y, barY) = (single, rows.Count) switch
                {
                    (true, _) => (12, 14),
                    (_, 2) => (i == 0 ? (3, 5) : (18, 20)),
                    _ => (3, 5),
                };
                DrawRow(g, rows[i].Label, rows[i].Percent, StateColor(rows[i].State), y, barY);
            }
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
