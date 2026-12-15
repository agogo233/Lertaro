using System.Runtime.InteropServices;
using System.Text;
using Lertaro.PluginSdk.Registries;

using Lertaro.Core.Wire;
using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;
using Lertaro.Core.Hook.Ipc;
namespace Lertaro.Core.Hook.Commands;

// Dispatches NavigateDialog and RestoreDialogFocus through IFileDialogAdapter in the Hook process,
// sharing the HWND-to-adapter lookup.
internal static class FileDialogCommandHandler
{
    // SetForegroundWindow does not land synchronously with the call that asked for it, so a guarded
    // NavigateTo would refuse a navigation whose foreground hand-off has not settled yet. This is the
    // same problem -- and the same cadence -- the App process already polls for before showing the
    // Quick Navigation menu (InlineSearchWindowQuickNavWiring.ShowQuickNavWhenDialogForeground).
    internal static readonly TimeSpan ForegroundHandoffTimeout = TimeSpan.FromMilliseconds(600);

    public static void HandleNavigateDialog(HookProcess process, IpcMessage msg)
    {
        var dialogHwnd = (IntPtr)msg.Hwnd;
        var navPath = msg.StringVal1;
        if (dialogHwnd == IntPtr.Zero || string.IsNullOrEmpty(navPath)) return;

        // The one line that separates "the App never sent it" from "the Hook could not act on it": every
        // refusal below used to be silent, so a card whose Enter went nowhere left nothing behind.
        Logger.Log($"[FileDialogCommandHandler] NavigateDialog 0x{dialogHwnd.ToInt64():x} -> '{navPath}' (restoreFocus={msg.BoolVal}).", LogLevel.Debug);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                // Resolving a favorite on a disconnected drive can take time. Only hand focus back
                // while the dialog (or its owned inline card) is still in front, never over another app.
                if (ResolveAdapter(process, dialogHwnd) is { } adapter)
                {
                    Logger.Log($"[FileDialogCommandHandler] Guard for 0x{dialogHwnd.ToInt64():x}: "
                        + $"fg={DescribeForeground()}.", LogLevel.Debug);
                    if (msg.BoolVal && !IsForegroundDialogOrOwnedWindow(dialogHwnd, process))
                    {
                        // Its own line, because refusing here drops the navigation the user just asked for with
                        // nothing on screen to explain it.
                        Logger.Log(
                            $"[FileDialogCommandHandler] Not navigating 0x{dialogHwnd:x} to '{navPath}': it is "
                            + "neither the foreground window nor that window's owner.",
                            LogLevel.Debug);
                        return;
                    }
                    // Through the logging wrapper: the card is already gone when this fails, so hook.log is
                    // the only place a navigation that quietly went nowhere can still be seen.
                    NavigateLoggingFailures(adapter, dialogHwnd, navPath, msg.BoolVal);
                }
                else
                {
                    // A window no adapter claims cannot be driven at all -- and until this line, that answer
                    // was indistinguishable from the message never arriving.
                    Logger.Log($"[FileDialogCommandHandler] No adapter matched 0x{dialogHwnd.ToInt64():x};"
                        + $" cannot navigate it to '{navPath}'.", LogLevel.Warn);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[FileDialogCommandHandler] NavigateTo threw: {ex.Message}", LogLevel.Error);
            }
        });
    }

    private static bool IsForegroundDialogOrOwnedWindow(IntPtr dialogHwnd, HookProcess? process = null) =>
        IsForegroundDialogOrOwnedWindowForTests(dialogHwnd, process?.AppProcessId);

    // Test seam: the live foreground read is substituted; the walk and the App-pid allowance are real.
    // The pid (not the whole HookProcess) is the seam, so tests need not construct a HookProcess and its
    // IpcServer.
    internal static bool IsForegroundDialogOrOwnedWindowForTests(IntPtr dialogHwnd, uint? appPid,
        Func<IntPtr>? foregroundWindow = null,
        Func<IntPtr, uint>? getWindowThreadProcessId = null)
    {
        var foreground = (foregroundWindow ?? ExplorerNativeHooks.GetForegroundWindow)();
        // The dialog itself, its children, or its owned inline card count as "the dialog is in front".
        if (IsDialogOrOwnedWindow(dialogHwnd, foreground)) return true;
        // The card that initiates navigation belongs to the App process. When that card (or the
        // Quick Navigation menu, also an App window) is the foreground, the guard must accept the
        // hand-off -- this is the "or its owned inline card" half of the guard's own comment, which
        // a window-relationship walk alone cannot see across the process boundary.
        if (appPid is { } pid && pid != 0)
        {
            try
            {
                var fgPid = getWindowThreadProcessId != null
                    ? getWindowThreadProcessId(foreground)
                    : ExplorerNativeHooks.GetWindowThreadProcessId(foreground, out var livePid) == 0 ? 0 : livePid;
                if (fgPid == pid) return true;
            }
            catch { }
        }
        return false;
    }

    // A favorite can be invoked while our inline card owns the foreground. Restore focus in the
    // same work item, before filling the path: separate IPC requests would race on pool threads.
    // The adapter's existing foreground check still decides whether its delayed Enter is safe.
    internal static bool Navigate(IFileDialogAdapter adapter, IntPtr dialogHwnd, string path, bool restoreFocus,
        Func<IntPtr>? foregroundWindow = null, TimeSpan? foregroundHandoffTimeout = null,
        Action<IntPtr>? setForegroundWindow = null)
    {
        if (restoreFocus)
        {
            if (!adapter.RestoreFocus(dialogHwnd))
            {
                Logger.Log($"[FileDialogCommandHandler] RestoreFocus refused 0x{dialogHwnd:x} '{path}'."
                    + " No name field to focus, or handing focus back to it failed.", LogLevel.Warn);
                return false;
            }
            if (!WaitForForeground(dialogHwnd, foregroundWindow, foregroundHandoffTimeout))
            {
                Logger.Log($"[FileDialogCommandHandler] Foreground hand-off to 0x{dialogHwnd:x} did not settle within "
                    + $"{(foregroundHandoffTimeout ?? ForegroundHandoffTimeout).TotalMilliseconds:0}ms; '{path}' not written.", LogLevel.Warn);
                return false;
            }

            // The Quick Navigation menu closes on the App's UI thread while it is doing so, and its close
            // hands the activation to one of our OWN windows -- which can land AFTER the hand-off just
            // settled. That is how a successful restore still ends with the adapter refusing ("walked past
            // its owned card"). The App granted the hook SetForegroundWindow on every send, so steal the
            // foreground back and wait for it a second time; if that second wait does not settle, refuse
            // the navigation into a window the user is not looking at. The check accepts the dialog's own
            // owned card, which legitimately keeps the foreground during the hand-off.
            if (!IsDialogOrOwnedWindow(dialogHwnd, (foregroundWindow ?? ExplorerNativeHooks.GetForegroundWindow)()))
            {
                if (setForegroundWindow != null) setForegroundWindow(dialogHwnd);
                else _ = ExplorerNativeHooks.SetForegroundWindow(dialogHwnd);
                if (!WaitForForeground(dialogHwnd, foregroundWindow, foregroundHandoffTimeout))
                {
                    Logger.Log($"[FileDialogCommandHandler] Foreground hand-off to 0x{dialogHwnd.ToInt64():x} was stolen back "
                        + $"after it settled and did not settle again; '{path}' not written.", LogLevel.Warn);
                    return false;
                }
            }
        }
        Logger.Log($"[FileDialogCommandHandler] NavigateTo entry for 0x{dialogHwnd.ToInt64():x}: "
            + $"fg={DescribeForeground()}.", LogLevel.Debug);
        if (adapter.NavigateTo(dialogHwnd, path)) return true;

        // The field logs (2026-12) show a steal that lands after every check above: the OS hands the
        // menu's activation back asynchronously, and it arrives between the last foreground read and
        // the adapter's own gate -- the entry log's process-name lookup alone opens a tens-of-ms
        // window. The menu teardown is fully over by the time NavigateTo declines, and the steal is
        // one-shot, so re-grabbing at the exact point of refusal wins. Only steal when the foreground
        // really moved again: a plain refusal leaves the dialog (or its owned card) in front and has
        // nothing to retry.
        if (restoreFocus
            && !IsDialogOrOwnedWindow(dialogHwnd, (foregroundWindow ?? ExplorerNativeHooks.GetForegroundWindow)()))
        {
            if (setForegroundWindow != null) setForegroundWindow(dialogHwnd);
            else _ = ExplorerNativeHooks.SetForegroundWindow(dialogHwnd);
            if (WaitForForeground(dialogHwnd, foregroundWindow, foregroundHandoffTimeout)
                && adapter.NavigateTo(dialogHwnd, path))
            {
                Logger.Log($"[FileDialogCommandHandler] The foreground of 0x{dialogHwnd.ToInt64():x} was stolen between the "
                    + $"hand-off and the adapter's gate; re-grabbed it and navigated to '{path}' on the second try.", LogLevel.Info);
                return true;
            }
            Logger.Log($"[FileDialogCommandHandler] Re-grabbed the foreground of 0x{dialogHwnd.ToInt64():x} after the first "
                + $"refusal, but '{path}' still not written.", LogLevel.Warn);
        }
        return false;
    }

    // Belt-and-suspenders: SetForegroundWindow is asynchronous. Wait for the dialog -- or its owned
    // inline card, which legitimately holds the foreground during the hand-off -- to report as the
    // foreground before moving on, bounded (default 600ms). Mirrors the same polling cadence the App
    // process already uses for the same problem
    // (InlineSearchWindowQuickNavWiring.ShowQuickNavWhenDialogForeground, 10ms/200ms).
    private static bool WaitForForeground(IntPtr dialogHwnd, Func<IntPtr>? foregroundWindow, TimeSpan? timeout = null)
    {
        var getFg = foregroundWindow ?? ExplorerNativeHooks.GetForegroundWindow;
        var deadline = Environment.TickCount64 + (long)(timeout ?? ForegroundHandoffTimeout).TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (IsDialogOrOwnedWindow(dialogHwnd, getFg())) return true;
            Thread.Sleep(10);
        }
        return IsDialogOrOwnedWindow(dialogHwnd, getFg());
    }

    // The inline card is owned by the dialog, so handing focus back can leave the card (or a child of
    // either) in front for a moment. Anything else in front means the user switched away.
    internal static bool IsDialogOrOwnedWindow(IntPtr dialogHwnd, IntPtr foreground) =>
        ExplorerWindowRelationshipHelper.IsDescendantOrOwned(dialogHwnd, foreground);

    /// <summary>
    /// The same navigation, off the caller's thread and never throwing into it: NavigateTo sends messages into
    /// another process, so the tracker thread that owns the state cannot be the one that waits for it, and an
    /// adapter fault must not escape a pool thread (which takes the whole hook process -- and every global
    /// hotkey -- down with it).
    /// </summary>
    /// <remarks>
    /// The adapter is resolved HERE, from the handle, rather than handed in from the caller's snapshot: see
    /// <see cref="ResolveAdapter(ExplorerTracker?, IntPtr)"/>.
    /// </remarks>
    internal static void NavigateOffThread(ExplorerTracker? tracker, IntPtr dialogHwnd, string path, bool restoreFocus = false) =>
        ThreadPool.QueueUserWorkItem(_ => NavigateResolvingAdapter(tracker, dialogHwnd, path, restoreFocus));

    /// <summary>Resolves the adapter for the window that is actually being navigated, then navigates.</summary>
    internal static void NavigateResolvingAdapter(ExplorerTracker? tracker, IntPtr dialogHwnd, string path, bool restoreFocus = false)
    {
        IFileDialogAdapter? adapter;
        try
        {
            adapter = ResolveAdapter(tracker, dialogHwnd);
        }
        catch (Exception ex)
        {
            Logger.Log($"[FileDialogCommandHandler] Resolving an adapter for 0x{dialogHwnd:x} threw: {ex.Message}", LogLevel.Error);
            return;
        }

        if (adapter == null)
        {
            Logger.Log($"[FileDialogCommandHandler] No adapter matched 0x{dialogHwnd:x}; it cannot be navigated to '{path}'.", LogLevel.Warn);
            return;
        }

        NavigateLoggingFailures(adapter, dialogHwnd, path, restoreFocus);
    }

    /// <summary>The work item's body, callable directly so its two failure modes can be exercised.</summary>
    internal static void NavigateLoggingFailures(IFileDialogAdapter adapter, IntPtr dialogHwnd, string path, bool restoreFocus = false)
    {
        try
        {
            if (!Navigate(adapter, dialogHwnd, path, restoreFocus))
                Logger.Log($"[FileDialogCommandHandler] Adapter {adapter.GetType().Name} declined to navigate "
                    + $"0x{dialogHwnd.ToInt64():x} to '{path}' (dialog enabled={IsWindowEnabled(dialogHwnd)}, "
                    + $"fg={DescribeForeground()}).", LogLevel.Warn);
        }
        catch (Exception ex)
        {
            Logger.Log($"[FileDialogCommandHandler] NavigateTo threw for 0x{dialogHwnd:x}: {ex.Message}", LogLevel.Error);
        }
    }

    public static void HandleRestoreDialogFocus(HookProcess process, IpcMessage msg)
    {
        var activeHwnd = (IntPtr)msg.Hwnd;
        if (activeHwnd == IntPtr.Zero) return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                ResolveAdapter(process, activeHwnd)?.RestoreFocus(activeHwnd);
            }
            catch (Exception ex)
            {
                Logger.Log($"[FileDialogCommandHandler] RestoreFocus threw: {ex.Message}", LogLevel.Error);
            }
        });
    }

    /// <summary>
    /// The adapter for <paramref name="hwnd"/> as it is right now.
    /// </summary>
    /// <remarks>
    /// The registry is asked FIRST, by handle, and the tracker's cached adapter is only the fallback. The
    /// cached one was resolved at the instant the window was classified, and the tracker deliberately
    /// re-derives it afterwards: two adapters divide the common dialogs on a child window that is built after
    /// the dialog appears, so the adapter that won the first frame can be the wrong one for the window in
    /// front of the user now. Handing that one to NavigateTo gets a silent false -- the tracker's own
    /// re-derivation exists for the same reason (PR #352).
    /// </remarks>
    internal static IFileDialogAdapter? ResolveAdapter(ExplorerTracker? tracker, IntPtr hwnd)
    {
        var matched = MatchByHandle(hwnd);
        if (matched != null) return matched;

        return tracker != null && tracker.ActiveHwnd == hwnd ? tracker.ActiveAdapter : null;
    }

    private static IFileDialogAdapter? MatchByHandle(IntPtr hwnd)
    {
        var sbClass = new StringBuilder(256);
        ExplorerNativeHooks.GetClassName(hwnd, sbClass, sbClass.Capacity);
        var className = sbClass.ToString();
        var processName = "Unknown";
        try
        {
            ExplorerNativeHooks.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != 0)
            {
                using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
                processName = proc.ProcessName;
            }
        }
        catch { }
        var adapter = FileDialogAdapterRegistry.GetMatchingAdapter(hwnd, className, processName);
        // Which adapter owns a window is otherwise invisible, and two of them returning true while doing
        // nothing is exactly how a navigation disappears without a trace.
        Logger.Log($"[FileDialogCommandHandler] 0x{hwnd.ToInt64():x} class='{className}' process='{processName}'"
            + $" matched {adapter?.GetType().Name ?? "no adapter"}.", LogLevel.Debug);
        return adapter;
    }

    private static IFileDialogAdapter? ResolveAdapter(HookProcess process, IntPtr hwnd) => ResolveAdapter(process.ExplorerTracker, hwnd);

    // The three-point trace behind the parentless/non-activating-dialog investigation (2026-12): naming the
    // exact window that holds the foreground at the guard, at the adapter's entry, and at the decline names
    // the party that pulls the foreground away from a dialog the hand-off just reached. Without it the only
    // fact on record is "the walk lost" -- not which window beat the hand-off, nor whether the dialog itself
    // was even enabled while it did.
    private static string DescribeForeground()
    {
        var foreground = ExplorerNativeHooks.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return "0x0 (no foreground window)";

        var sbClass = new StringBuilder(256);
        ExplorerNativeHooks.GetClassName(foreground, sbClass, sbClass.Capacity);
        // The class alone cannot tell our windows apart -- every WPF window answers as
        // 'HwndWrapper[Lertaro.App;;GUID]', so the decline logs carry the title to name the thief.
        var sbTitle = new StringBuilder(256);
        _ = ExplorerNativeHooks.GetWindowText(foreground, sbTitle, sbTitle.Capacity);
        var pid = ExplorerNativeHooks.GetWindowThreadProcessId(foreground, out var processId) == 0 ? 0u : processId;
        var processName = "?";
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            processName = process.ProcessName;
        }
        catch { }
        return $"0x{foreground.ToInt64():x} class='{sbClass}' title='{sbTitle}' pid={pid} ({processName})";
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);
}
