using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;

namespace Lertaro.Plugins.Arke;

// Path detection only: the adapter tells Lertaro what Arke shows and which folders it has open.
// Navigation deliberately does not happen: ExecuteItem returns false, LocateItem keeps its false
// interface default, and NavigateInUserApp stays false. Typing never takes over the Arke window.
public sealed class ArkeAdapter : IInlineSearchAdapter, IActivePathCollector
{
    public string Name => "arke";
    public string TargetName => Name;
    public bool IsFileExplorer => true;

    // The class name alone is not enough to claim a window (another tool could register "ArkeWindow");
    // the three-argument overload below adds the process name and a live-window check.
    public bool CanHandle(string className) => false;

    public bool CanHandle(nint hwnd, string className, string processName) =>
        hwnd != 0
        && className == "ArkeWindow"
        && processName.Equals("arke", StringComparison.OrdinalIgnoreCase)
        && ArkeWindow.From(hwnd) is not null;

    public bool CanTrigger(nint focusedHwnd, string className) => false;
    public bool CanEnterActionsMode(nint hwnd) => false;

    public bool ExecuteItem(nint hwnd, string path, string searchInput) => false;

    public bool GetDockBounds(nint hwnd, out AdapterRect rect)
    {
        rect = default;
        return false;
    }

    public string? GetSearchScope(nint hwnd) =>
        ArkeWindow.From(hwnd) is { } window ? ArkeProtocol.ActiveFolder(window) : null;

    public string? TryGetPath(nint activeHwnd, string activeClassName, nint windowHwnd, string windowClassName, string processName) =>
        GetSearchScope(windowHwnd != 0 ? windowHwnd : activeHwnd);

    public IReadOnlyList<OpenedFolder> GetOpenedFolders() => ArkeProtocol.OpenedFolders();
}
