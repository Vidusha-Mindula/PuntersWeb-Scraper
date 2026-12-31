using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PuntersScraper.Core.Scraping;

/// <summary>
/// Removes or restores the taskbar button of the scraper's browser, so nobody closes the hidden
/// browser from there by accident. Only the button changes: hiding or minimizing the window itself
/// would make the browser throttle its pages. Windows-only, and best effort.
/// </summary>
internal static class TaskbarButton
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    private class TaskbarList;

    /// <param name="browserProcess">The browser, when this app started it itself.</param>
    /// <param name="launchedAfterUtc">Otherwise, when Playwright was asked to start it: its own
    /// browsers are found by start time and install folder, never the user's.</param>
    public static Task SetVisibleAsync(Process? browserProcess, DateTime launchedAfterUtc, bool visible)
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;

        var done = new TaskCompletionSource();
        // The shell's taskbar object needs a single-threaded apartment.
        var thread = new Thread(() =>
        {
            try { SetVisible(browserProcess, launchedAfterUtc, visible); }
            catch { /* cosmetic only: never fail a scrape over it */ }
            finally { done.SetResult(); }
        }) { IsBackground = true };
#pragma warning disable CA1416 // guarded by IsWindows above
        thread.SetApartmentState(ApartmentState.STA);
#pragma warning restore CA1416
        thread.Start();
        return done.Task;
    }

    private static void SetVisible(Process? browserProcess, DateTime launchedAfterUtc, bool visible)
    {
        var pids = browserProcess is not null
            ? new HashSet<uint> { (uint)browserProcess.Id }
            : FindPlaywrightBrowsers(launchedAfterUtc);

        var taskbar = (ITaskbarList)new TaskbarList();
        taskbar.HrInit();
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pids.Contains(pid) && IsWindowVisible(hWnd) && GetParent(hWnd) == IntPtr.Zero)
            {
                if (visible) taskbar.AddTab(hWnd);
                else taskbar.DeleteTab(hWnd);
            }
            return true;
        }, IntPtr.Zero);
    }

    private static HashSet<uint> FindPlaywrightBrowsers(DateTime launchedAfterUtc)
    {
        var pids = new HashSet<uint>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.ProcessName is not ("chrome" or "firefox" or "msedge")) continue;
                try
                {
                    if (process.StartTime.ToUniversalTime() >= launchedAfterUtc
                        && process.MainModule?.FileName.Contains("ms-playwright", StringComparison.OrdinalIgnoreCase) == true)
                        pids.Add((uint)process.Id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already exited, or not ours to inspect.
                }
            }
        }
        return pids;
    }
}
