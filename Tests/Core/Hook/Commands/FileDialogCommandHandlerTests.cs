using Lertaro.Core.Hook.Commands;
using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;

namespace Lertaro.Core.Tests.Hook.Commands;

[TestClass]
public sealed class FileDialogCommandHandlerTests
{
    private static readonly IntPtr Dialog = new(42);
    private const string Folder = @"C:\收藏\";

    [TestMethod]
    public void Navigate_Favorite_RestoresFocusBeforeWritingTheExactPath()
    {
        var adapter = new RecordingAdapter();
        var foreground = new IntPtr(99); // Inline card initially owns the foreground.
        adapter.OnRestore = () => foreground = Dialog;

        Assert.IsTrue(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, () => foreground));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(Dialog, adapter.Window);
        Assert.AreEqual(Folder, adapter.Path);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Navigate_FocusWasNotTransferred_DoesNotWritePath(bool reportedSuccess)
    {
        // Some adapters return true even when Windows refuses SetForegroundWindow.
        var adapter = new RecordingAdapter { RestoreResult = reportedSuccess };

        Assert.IsFalse(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, () => new IntPtr(99)));

        CollectionAssert.AreEqual(new[] { "focus" }, adapter.Calls);
        Assert.IsNull(adapter.Path);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Navigate_ExistingInlineRoute_PreservesAdapterResultWithoutRestoringFocus(bool result)
    {
        var adapter = new RecordingAdapter { NavigateResult = result };

        Assert.AreEqual(result, FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, false,
            () => throw new AssertFailedException("The existing route must not query foreground.")));

        CollectionAssert.AreEqual(new[] { "navigate" }, adapter.Calls);
        Assert.AreEqual(Folder, adapter.Path);
    }

    [TestMethod]
    public void Navigate_AdapterDeclinesAfterFocus_ReturnsFailure()
    {
        var adapter = new RecordingAdapter { NavigateResult = false };
        Assert.IsFalse(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, () => Dialog));
        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
    }

    [TestMethod]
    public void Navigate_ForegroundLandsLate_WaitsForItBeforeNavigating()
    {
        // SetForegroundWindow is asynchronous: right after RestoreFocus the old window (99) is still
        // foreground, and only after a few polls does the dialog report in. The wait must absorb that
        // instead of refusing the navigation the user asked for -- the refusal was what made the same
        // click need several tries.
        var adapter = new RecordingAdapter();
        var polls = 0;
        Func<IntPtr> lateForeground = () => ++polls <= 5 ? new IntPtr(99) : Dialog;

        Assert.IsTrue(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, lateForeground,
            foregroundHandoffTimeout: TimeSpan.FromMilliseconds(500)));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(Folder, adapter.Path);
        Assert.IsTrue(polls > 1, "The wait must poll more than once before giving up.");
    }

    [TestMethod]
    public void Navigate_ForegroundNeverArrives_TimesOutAndRefuses()
    {
        var adapter = new RecordingAdapter();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, () => new IntPtr(99),
            foregroundHandoffTimeout: TimeSpan.FromMilliseconds(60));
        sw.Stop();

        Assert.IsFalse(result);
        CollectionAssert.AreEqual(new[] { "focus" }, adapter.Calls);
        Assert.IsNull(adapter.Path);
        // The wait is bounded: at the deadline it must give up rather than park the worker. The test
        // injects its own timeout so it asserts the shape, not wall-clock timing.
        Assert.IsTrue(sw.ElapsedMilliseconds >= 50, "The wait must hold for the hand-off window before refusing.");
        Assert.IsTrue(sw.ElapsedMilliseconds < 1_000, "The wait must be bounded, not unbounded.");
    }

    [TestMethod]
    public void IsForegroundDialogOrOwnedWindow_AppWindowInFront_IsAccepted()
    {
        // The card that initiates the navigation belongs to the App process; at the instant the message
        // arrives, that card is the foreground window. The guard must accept it -- the comment on the
        // guard itself says "the dialog (or its owned inline card) is still in front".
        Assert.IsTrue(InvokeIsForegroundDialogOrOwnedWindow(new HookProcessDouble(7), new IntPtr(7), fgPid: 7));
    }

    [TestMethod]
    public void IsForegroundDialogOrOwnedWindow_UnrelatedAppInFront_IsRefused()
    {
        Assert.IsFalse(InvokeIsForegroundDialogOrOwnedWindow(new HookProcessDouble(7), new IntPtr(8), fgPid: 8));
    }

    [TestMethod]
    public void IsForegroundDialogOrOwnedWindow_DialogItselfInFront_IsAccepted()
    {
        // The walk accepts as soon as the foreground IS the dialog, before any pid comparison.
        Assert.IsTrue(InvokeIsForegroundDialogOrOwnedWindow(new HookProcessDouble(7), Dialog, fgPid: 999));
    }

    // The guard's owner walk needs real windows; only the App-pid allowance and the dialog
    // short-circuit are testable without a window station. The live foreground read is substituted,
    // the walk and the pid comparison are the real code. fgPid is the return value of
    // GetWindowThreadProcessId for the foreground window (not GetParent -- no real windows here).
    private static bool InvokeIsForegroundDialogOrOwnedWindow(HookProcessDouble process, IntPtr foreground, uint fgPid)
        => FileDialogCommandHandler.IsForegroundDialogOrOwnedWindowForTests(Dialog, process, () => foreground,
            getWindowPid: _ => fgPid);

    private sealed class HookProcessDouble
    {
        public uint AppProcessId { get; }
        public HookProcessDouble(uint appPid) => AppProcessId = appPid;
    }

    private sealed class RecordingAdapter : IFileDialogAdapter
    {
        public List<string> Calls { get; } = [];
        public bool RestoreResult { get; init; } = true;
        public bool NavigateResult { get; init; } = true;
        public Action? OnRestore { get; set; }
        public IntPtr Window { get; private set; }
        public string? Path { get; private set; }

        public bool RestoreFocus(IntPtr hwnd)
        {
            Calls.Add("focus");
            Window = hwnd;
            OnRestore?.Invoke();
            return RestoreResult;
        }

        public bool NavigateTo(IntPtr hwnd, string path)
        {
            Calls.Add("navigate");
            Window = hwnd;
            Path = path;
            return NavigateResult;
        }

        public bool CanHandle(IntPtr hwnd, string className, string processName) => true;
        public string? GetCurrentPath(IntPtr hwnd) => null;
        public bool GetDockBounds(IntPtr hwnd, out AdapterRect rect) { rect = default; return false; }
    }
}
