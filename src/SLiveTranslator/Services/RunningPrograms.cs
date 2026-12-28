using System;
using System.Collections.Generic;
using System.Text;
using SLiveTranslator.Capture;

namespace SLiveTranslator.Services;

/// <summary>A program with a window open, to pick a game from.</summary>
/// <param name="ProcessName">The executable without ".exe", as a game profile names it.</param>
/// <param name="Title">The title of its frontmost window.</param>
public sealed record RunningProgram(string ProcessName, string Title)
{
    public string Label => Title.Equals(ProcessName, StringComparison.OrdinalIgnoreCase) ? Title : $"{Title}  ({ProcessName})";
}

/// <summary>The programs that show a window on the desktop or in the taskbar, the one used last first: a game just switched away from is near the top.</summary>
public static class RunningPrograms
{
    /// <summary>Windows' own frames. ApplicationFrameHost holds every Store app's window, so naming it would match all of them.</summary>
    static readonly HashSet<string> Shell = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ApplicationFrameHost", "TextInputHost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "LockApp",
    };

    public static IReadOnlyList<RunningProgram> List()
    {
        var windows = new List<(int ProcessId, string Title)>();
        Native.EnumWindows((hwnd, _) => // front to back
        {
            if (IsAppWindow(hwnd) && Title(hwnd) is { Length: > 0 } title)
            {
                Native.GetWindowThreadProcessId(hwnd, out uint id);
                windows.Add(((int)id, title));
            }
            return true;
        }, IntPtr.Zero);
        return From(windows, SystemWindowProbe.Instance.ProcessName, Environment.ProcessId);
    }

    /// <summary>One entry per program, with the title of its first window; this app and Windows' own frames are left out.</summary>
    internal static IReadOnlyList<RunningProgram> From(IEnumerable<(int ProcessId, string Title)> windows, Func<int, string?> nameOf, int ownProcessId)
    {
        var programs = new List<RunningProgram>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, title) in windows)
        {
            if (id == ownProcessId || nameOf(id) is not { Length: > 0 } name || Shell.Contains(name) || !seen.Add(name)) continue;
            programs.Add(new RunningProgram(name, title.Trim()));
        }
        return programs;
    }

    /// <summary>Visible (minimized counts), no tool window, and not cloaked: Windows keeps hidden windows of suspended apps "visible".</summary>
    static bool IsAppWindow(IntPtr hwnd) =>
        Native.IsWindowVisible(hwnd)
        && (Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_TOOLWINDOW) == 0
        && !(Native.DwmGetWindowFlag(hwnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0);

    static string Title(IntPtr hwnd)
    {
        var text = new StringBuilder(256);
        return Native.GetWindowText(hwnd, text, text.Capacity) > 0 ? text.ToString().Trim() : "";
    }
}
