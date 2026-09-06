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
    // ITaskbarList3 (only the slots up to the ones we call need declaring)
    void SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
    void SetProgressState(IntPtr hwnd, TbpFlag tbpFlags);
}

[ComImport]
[Guid("56fdf344-fd6d-11d0-958a-006097c9a090")]
internal class TaskbarList { }

/// <summary>
/// Draws the usage indicator directly on the Windows taskbar button:
/// green under 70% of budget, yellow to 90%, red beyond. The live rate-limit
/// percentage Claude Code shows in /usage is server-side, so this reflects
/// local tokens vs. the user's configured budgets.
/// </summary>
internal sealed class TaskbarProgressService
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
}
