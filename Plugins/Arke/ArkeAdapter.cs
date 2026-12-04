using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;

namespace Lertaro.Plugins.Arke;

// Path detection only: the collector tells Lertaro what Arke shows and which folders it has open.
// Inline search / quick nav live in ArkeInlineSearchAdapter; this class is deliberately not an
// IInlineSearchAdapter so the two do not compete for the same host window. The local window
// channel (WmQuery fast path + CLI fallback) is used rather than the upstream one.
public sealed class ArkeAdapter : IActivePathCollector
{
    public string Name => "arke";
    public string TargetName => Name;

    // The class name alone is not enough to claim a window (another tool could register "ArkeWindow");
    // the three-argument overload below adds the process name and a live-window check.
    public bool CanHandle(string className) => false;

    public bool CanHandle(nint hwnd, string className, string processName) =>
        hwnd != 0
        && className == "ArkeWindow"
        && processName.Equals("arke", StringComparison.OrdinalIgnoreCase)
        && ArkeWindow.From(hwnd) is not null;

    public string? TryGetPath(nint activeHwnd, string activeClassName, nint windowHwnd, string windowClassName, string processName) =>
        ArkeWindow.From(windowHwnd != 0 ? windowHwnd : activeHwnd) is { } window
            ? ArkeProtocol.ActiveFolder(window)
            : null;

    public IReadOnlyList<OpenedFolder> GetOpenedFolders() => ArkeProtocol.OpenedFolders();
}
