using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Lertaro.PluginSdk.Helpers;

namespace Lertaro.Plugins.Arke;

internal sealed record ArkeWindow(nint Handle, int Pid, string Image)
{
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int processId);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    // A top-level Arke window: the GA_ROOT check keeps child controls out, the executable name check
    // keeps an "arke" process whose image is not arke.exe out.
    internal static ArkeWindow? From(nint hwnd)
    {
        if (hwnd == 0 || GetAncestor(hwnd, 2) != hwnd || GetWindowThreadProcessId(hwnd, out var pid) == 0)
            return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.ProcessName.Equals("arke", StringComparison.OrdinalIgnoreCase)) return null;
            var image = process.MainModule?.FileName;
            return image != null && Path.GetFileName(image).Equals("arke.exe", StringComparison.OrdinalIgnoreCase)
                ? new(hwnd, pid, image) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException
            or AccessViolationException)
        {
            // AccessViolationException: reading MainModule of a 32-bit arke.exe from a 64-bit process can
            // fault inside the P/Invoke; treating it as "unrecognized window" keeps the poller alive.
            return null;
        }
    }

    internal static IReadOnlyList<ArkeWindow> Visible() => OpenFolderWindowEnumerator.FindVisibleWindows(
        hwnd => OpenFolderWindowEnumerator.GetProcessName(hwnd).Equals("arke", StringComparison.OrdinalIgnoreCase))
        .Select(From).OfType<ArkeWindow>()
        .ToList();
}
