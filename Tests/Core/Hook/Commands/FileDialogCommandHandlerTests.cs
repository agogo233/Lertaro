using System.Runtime.InteropServices;
using Lertaro.Core.Hook;
using Lertaro.Core.Hook.Commands;
using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;

namespace Lertaro.Core.Tests.Hook.Commands;

[TestClass]
public sealed class FileDialogCommandHandlerTests
{
    private static readonly IntPtr Dialog = new(42);
    private const string Folder = @"C:\收藏\";
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CHILD = 0x40000000;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NavigateResolvingAdapter_BackgroundDialog_DoesNotRestoreOrSubmit(bool autoFollow)
    {
        var hwnd = CreateWindow("STATIC", IntPtr.Zero, WS_POPUP);
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, hwnd);
            var adapter = new RecordingAdapter();
            using var tracker = new ExplorerTracker { ActiveHwnd = hwnd, ActiveAdapter = adapter };
            FileDialogCommandHandler.NavigateResolvingAdapter(tracker, hwnd, @"Y:\Reports\",
                restoreFocus: !autoFollow, autoFollow: autoFollow);
            Assert.IsEmpty(adapter.Calls);
        }
        finally
        {
            DestroyWindow(hwnd);
        }
    }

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
    public void Navigate_ForegroundStolenAfterHandoff_ReGrabsAndNavigates()
    {
        // The Quick Navigation menu's close lands its activation hand-back AFTER the first hand-off
        // settled: the read right before NavigateTo sees a different window again. The re-grab must put
        // the dialog back and wait for it before writing the path.
        var adapter = new RecordingAdapter();
        var reads = 0;
        var grabs = 0;
        // read 1: the first settle. read 2: the steal. read 3: the settle the re-grab waited for.
        Func<IntPtr> stolenForeground = () => ++reads switch { 1 => Dialog, 2 => new IntPtr(99), _ => Dialog };

        Assert.IsTrue(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, stolenForeground,
            foregroundHandoffTimeout: TimeSpan.FromMilliseconds(500), setForegroundWindow: _ => grabs++,
            appPid: 7, getWindowThreadProcessId: _ => 7));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(Folder, adapter.Path);
        Assert.AreEqual(1, grabs, "The stolen hand-off must trigger exactly one re-grab.");
    }

    [TestMethod]
    public void Navigate_ForegroundHeld_DoesNotReGrab()
    {
        // Nothing stole the foreground after the hand-off settled: the re-grab path must stay cold, so a
        // well-behaved navigation costs one extra foreground read and no SetForegroundWindow of its own.
        var adapter = new RecordingAdapter();
        var grabs = 0;

        Assert.IsTrue(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, () => Dialog,
            TimeSpan.FromMilliseconds(500), _ => grabs++));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(0, grabs, "No steal, no re-grab.");
    }

    [TestMethod]
    public void Navigate_ReGrabStillLoses_Refuses()
    {
        // Even the second wait times out: the navigation is refused rather than written into a window
        // the user is not looking at -- the same refusal the first wait produces.
        var adapter = new RecordingAdapter();
        var reads = 0;
        var grabs = 0;
        Func<IntPtr> stubbornForeground = () => ++reads == 1 ? Dialog : new IntPtr(99);

        Assert.IsFalse(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, stubbornForeground,
            TimeSpan.FromMilliseconds(60), _ => grabs++, appPid: 7, getWindowThreadProcessId: _ => 7));

        CollectionAssert.AreEqual(new[] { "focus" }, adapter.Calls);
        Assert.AreEqual(1, grabs);
    }

    [TestMethod]
    public void Navigate_DeclinedWithStolenForeground_ReGrabsAndRetries()
    {
        // The field failure (2026-12): the OS hands the menu's activation back asynchronously and it
        // arrives between the last foreground read and the adapter's own gate, so the FIRST NavigateTo
        // declines. The refusal point re-grabs the dialog and navigates on the second try.
        var adapter = new RecordingAdapter();
        var reads = 0;
        var grabs = 0;
        var navigations = 0;
        // reads 1-2: the first settle and the check right before NavigateTo. read 3: the steal the
        // refusal reveals. read 4: the settle the re-grab's own wait saw.
        Func<IntPtr> stolenLate = () => ++reads switch { 3 => new IntPtr(99), _ => Dialog };
        adapter.OnNavigate = () => ++navigations >= 2;

        Assert.IsTrue(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, stolenLate,
            foregroundHandoffTimeout: TimeSpan.FromMilliseconds(500), setForegroundWindow: _ => grabs++,
            appPid: 7, getWindowThreadProcessId: _ => 7));

        CollectionAssert.AreEqual(new[] { "focus", "navigate", "navigate" }, adapter.Calls);
        Assert.AreEqual(1, grabs, "Exactly one re-grab, at the refusal -- not during the hand-off.");
    }

    [TestMethod]
    public void Navigate_RetryStillDeclines_Refuses()
    {
        // The steal outlives the re-grab: the second wait never settles, the retry gives up, and the
        // navigation is refused -- the declined log then names whoever still holds the foreground.
        var adapter = new RecordingAdapter { NavigateResult = false };
        var reads = 0;
        var grabs = 0;
        // reads 1-2: the first settle and the pre-NavigateTo check. reads 3+: the foreground stays
        // stolen through the re-grab's own wait.
        Func<IntPtr> stubbornLate = () => ++reads switch { 1 or 2 => Dialog, _ => new IntPtr(99) };

        Assert.IsFalse(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, stubbornLate,
            TimeSpan.FromMilliseconds(60), _ => grabs++, appPid: 7, getWindowThreadProcessId: _ => 7));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(1, grabs, "One re-grab at the refusal; the retry's wait then times out.");
    }

    [TestMethod]
    public void Navigate_DeclinedWithForegroundHeld_DoesNotRetry()
    {
        // A plain refusal -- a bad path with the dialog still in front: no re-grab, no retry, one
        // NavigateTo. Retrying is only for the foreground that moved again.
        var adapter = new RecordingAdapter { NavigateResult = false };
        var grabs = 0;

        Assert.IsFalse(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, () => Dialog,
            TimeSpan.FromMilliseconds(500), _ => grabs++));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(0, grabs, "The dialog stayed in front; nothing to re-grab.");
    }

    [TestMethod]
    public void Navigate_ForegroundStolenByAnotherApp_DoesNotReGrab()
    {
        // The foreground moved again after the hand-off settled, but the holder is another
        // application's window (fgPid 8, App pid 7): the user switched away deliberately, so nothing
        // may take the foreground back over them. Navigation proceeds to the adapter with no
        // SetForegroundWindow of our own (its real foreground gate then declines; the stub accepts).
        var adapter = new RecordingAdapter();
        var reads = 0;
        var grabs = 0;
        Func<IntPtr> foreignForeground = () => ++reads switch { 1 => Dialog, _ => new IntPtr(99) };

        Assert.IsTrue(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, foreignForeground,
            foregroundHandoffTimeout: TimeSpan.FromMilliseconds(500), setForegroundWindow: _ => grabs++,
            appPid: 7, getWindowThreadProcessId: _ => 8));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(0, grabs, "Another application's window holds the foreground; leave it alone.");
    }

    [TestMethod]
    public void Navigate_DeclinedWithForeignForeground_DoesNotRetry()
    {
        // The refusal-point counterpart: the first NavigateTo declines and the foreground the refusal
        // reveals belongs to another application (fgPid 8, App pid 7). No re-grab, no retry -- the
        // user switched away, so the navigation is simply refused.
        var adapter = new RecordingAdapter { NavigateResult = false };
        var reads = 0;
        var grabs = 0;
        // reads 1-2: the first settle and the pre-NavigateTo check. read 3: the foreign holder the
        // refusal reveals.
        Func<IntPtr> foreignAtRefusal = () => ++reads switch { 1 or 2 => Dialog, _ => new IntPtr(99) };

        Assert.IsFalse(FileDialogCommandHandler.Navigate(adapter, Dialog, Folder, true, foreignAtRefusal,
            foregroundHandoffTimeout: TimeSpan.FromMilliseconds(500), setForegroundWindow: _ => grabs++,
            appPid: 7, getWindowThreadProcessId: _ => 8));

        CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        Assert.AreEqual(0, grabs, "Another application's window holds the foreground; no re-grab, no retry.");
    }

    [TestMethod]
    public void IsForegroundDialogOrOwnedWindow_AppWindowInFront_IsAccepted()
    {
        // The card that initiates the navigation belongs to the App process; at the instant the message
        // arrives, that card is the foreground window. The guard must accept it -- the comment on the
        // guard itself says "the dialog (or its owned inline card) is still in front".
        Assert.IsTrue(InvokeIsForegroundDialogOrOwnedWindow(appPid: 7, foreground: new IntPtr(7), fgPid: 7));
    }

    [TestMethod]
    public void IsForegroundDialogOrOwnedWindow_UnrelatedAppInFront_IsRefused()
    {
        Assert.IsFalse(InvokeIsForegroundDialogOrOwnedWindow(appPid: 7, foreground: new IntPtr(8), fgPid: 8));
    }

    [TestMethod]
    public void IsForegroundDialogOrOwnedWindow_DialogItselfInFront_IsAccepted()
    {
        // The walk accepts as soon as the foreground IS the dialog, before any pid comparison.
        Assert.IsTrue(InvokeIsForegroundDialogOrOwnedWindow(appPid: 999, foreground: Dialog, fgPid: 999));
    }

    // The guard's owner walk needs real windows; only the App-pid allowance and the dialog
    // short-circuit are testable without a window station. The live foreground read is substituted,
    // the walk and the pid comparison are the real code. fgPid is the return value of
    // GetWindowThreadProcessId for the foreground window (not GetParent -- no real windows here).
    private static bool InvokeIsForegroundDialogOrOwnedWindow(uint appPid, IntPtr foreground, uint fgPid)
        => FileDialogCommandHandler.IsForegroundDialogOrOwnedWindowForTests(Dialog, appPid, () => foreground,
            getWindowThreadProcessId: _ => fgPid);

    // The inline card is an owned window of its host dialog (GWL_HWNDPARENT, not a child or WS_POPUP
    // parent link), so handing focus back can leave the card in front for a moment. It still counts as
    // the dialog being in front; an unrelated window does not.
    [TestMethod]
    public void Navigate_OwnedWindowStillForegroundAfterRestore_Proceeds()
    {
        var dialog = CreateWindow("STATIC", IntPtr.Zero, WS_POPUP);
        var card = CreateWindow("STATIC", dialog, 0);
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, card);
            Assert.IsFalse(FileDialogCommandHandler.IsDialogOrOwnedWindow(dialog, IntPtr.Zero));
            Assert.IsTrue(FileDialogCommandHandler.IsDialogOrOwnedWindow(dialog, dialog));
            Assert.IsTrue(FileDialogCommandHandler.IsDialogOrOwnedWindow(dialog, card));

            var adapter = new RecordingAdapter();
            Assert.IsTrue(FileDialogCommandHandler.Navigate(adapter, dialog, Folder, true, () => card));
            CollectionAssert.AreEqual(new[] { "focus", "navigate" }, adapter.Calls);
        }
        finally
        {
            if (card != IntPtr.Zero) DestroyWindow(card);
            DestroyWindow(dialog);
        }
    }

    [TestMethod]
    public void Navigate_ChildOfOwnedWindow_CountsAsTheDialog()
    {
        var dialog = CreateWindow("STATIC", IntPtr.Zero, WS_POPUP);
        var card = CreateWindow("STATIC", dialog, 0);
        var child = CreateWindow("STATIC", card, WS_CHILD);
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, child);
            Assert.IsTrue(FileDialogCommandHandler.IsDialogOrOwnedWindow(dialog, child));
        }
        finally
        {
            if (child != IntPtr.Zero) DestroyWindow(child);
            if (card != IntPtr.Zero) DestroyWindow(card);
            DestroyWindow(dialog);
        }
    }

    [TestMethod]
    public void Navigate_UnrelatedWindowForegroundAfterRestore_DoesNotWritePath()
    {
        var dialog = CreateWindow("STATIC", IntPtr.Zero, WS_POPUP);
        var other = CreateWindow("STATIC", IntPtr.Zero, WS_POPUP);
        try
        {
            var adapter = new RecordingAdapter();
            Assert.IsFalse(FileDialogCommandHandler.Navigate(adapter, dialog, Folder, true, () => other));
            CollectionAssert.AreEqual(new[] { "focus" }, adapter.Calls);
            Assert.IsNull(adapter.Path);
        }
        finally
        {
            DestroyWindow(other);
            DestroyWindow(dialog);
        }
    }

    private static IntPtr CreateWindow(string className, IntPtr owner, int style) =>
        CreateWindowEx(0, className, null, style, 0, 0, 8, 8, owner, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string? title, int style,
        int x, int y, int width, int height, IntPtr owner, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    private sealed class RecordingAdapter : IFileDialogAdapter
    {
        public List<string> Calls { get; } = [];
        public bool RestoreResult { get; init; } = true;
        public bool NavigateResult { get; init; } = true;
        public Func<bool>? OnNavigate { get; set; }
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
            return OnNavigate?.Invoke() ?? NavigateResult;
        }

        public bool CanHandle(IntPtr hwnd, string className, string processName) => true;
        public string? GetCurrentPath(IntPtr hwnd) => null;
        public bool GetDockBounds(IntPtr hwnd, out AdapterRect rect) { rect = default; return false; }
    }
}
