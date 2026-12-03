using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;
using Lertaro.PluginSdk.Services;
using Lertaro.Plugins.Arke.Win32;

namespace Lertaro.Plugins.Arke;

// The window message is the fast path while an Arke window exists; the command line is the fallback that
// also works when only Arke's notification-area icon is up (a `state` request then answers without
// starting a visible UI).
internal static class ArkeProtocol
{
    // `selection` off: only folders and tabs are wanted, and a fully selected list would bloat the reply.
    private const string StateRequest = """{"v":1,"cmd":"state","selection":false}""";
    private const int CliTimeoutMs = 2000;

    // Test seams: when non-null they replace the real window/process plumbing (channel-decision tests).
    internal static Func<nint, string?>? WmQueryOverride;
    internal static Func<string, string?>? CliQueryOverride;
    internal static Func<string?, string?>? ExeOverride;

    internal static string? ActiveFolder(ArkeWindow window) =>
        ArkeStateParser.ActiveFolder(Query(window.Handle, window.Image), window.Handle);

    internal static IReadOnlyList<OpenedFolder> OpenedFolders()
    {
        var window = ArkeWindow.Visible().FirstOrDefault();
        return ArkeStateParser.OpenedFolders(Query(window?.Handle ?? 0, window?.Image));
    }

    internal static string? Query(nint targetHwnd, string? exeFromWindow)
    {
        string? json = null;
        if (targetHwnd != 0)
            json = (WmQueryOverride ?? RealWmQuery).Invoke(targetHwnd);
        if (json == null)
        {
            var exe = (ExeOverride ?? ResolveExe).Invoke(exeFromWindow);
            if (exe != null)
                json = (CliQueryOverride ?? RealCliQuery).Invoke(exe);
        }
        return json;
    }

    private static string? RealWmQuery(nint target) => WmQuery.Query(target, StateRequest);

    /// <summary>Exe discovery: the queried window's own image, the configured path, then the default installs.</summary>
    internal static string? ResolveExe(string? fromWindow)
    {
        if (!string.IsNullOrWhiteSpace(fromWindow)) return fromWindow;

        // GetSetting answers the default (empty) when the host has not wired settings yet, so no guard.
        var configured = PluginSettingsService.GetSetting(ArkePlugin.Id, "ExecutablePath", "");
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();

        // ponytail: the candidate list is deliberately short (the two Inno Setup default roots); scoop and
        // portable copies are found through the window's own image or the configured path instead.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local != string.Empty)
        {
            var currentUser = Path.Combine(local, "Programs", "Arke", "arke.exe");
            if (File.Exists(currentUser)) return currentUser;
        }
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (programFiles != string.Empty)
        {
            var classic = Path.Combine(programFiles, "Arke", "arke.exe");
            if (File.Exists(classic)) return classic;
        }
        return null;
    }

    private static string? RealCliQuery(string exe)
    {
        // `--api -` reads the request on standard input, sidestepping every shell quoting pitfall; Arke
        // prints one UTF-8 JSON line and exits 0 on success, 1 on an error reply.
        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("--api");
        startInfo.ArgumentList.Add("-");

        try
        {
            using var process = Process.Start(startInfo);
            if (process == null) return null;
            process.StandardInput.Write(StateRequest);
            process.StandardInput.Close();
            if (!process.WaitForExit(CliTimeoutMs))
            {
                try { process.Kill(true); }
                catch { /* the process is gone anyway */ }
                return null;
            }
            // ponytail: the reply is drained after the exit, which would block a child that writes more
            // than the 64KB stdout pipe buffer. `selection:false` keeps the reply to a few KB, well under
            // that ceiling. The upgrade path, if Arke ever answers a large `state`, is draining stdout on a
            // background task before waiting.
            var reply = process.StandardOutput.ReadLine();
            return process.ExitCode == 0 ? reply : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }
}
