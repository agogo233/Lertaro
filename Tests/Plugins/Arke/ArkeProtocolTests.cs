namespace Lertaro.Plugins.Arke.Tests;

// The channel-decision tests rewrite ArkeProtocol's static seams, so this class runs on its own
// thread (ClassLevel) even though the assembly default is MethodLevel.
[Parallelize(Scope = ExecutionScope.ClassLevel)]
[TestClass]
public sealed class ArkeProtocolTests
{
    private const string EmptyState = """{"v":1,"windows":[]}""";

    [TestInitialize]
    public void ResetSeams()
    {
        ArkeProtocol.WmQueryOverride = null;
        ArkeProtocol.CliQueryOverride = null;
        ArkeProtocol.ExeOverride = null;
    }

    [TestCleanup]
    public void ClearSeams()
    {
        ArkeProtocol.WmQueryOverride = null;
        ArkeProtocol.CliQueryOverride = null;
        ArkeProtocol.ExeOverride = null;
    }

    [TestMethod]
    public void AnAnsweringWindowMeansTheCommandLineIsNeverStarted()
    {
        ArkeProtocol.WmQueryOverride = _ => EmptyState;
        ArkeProtocol.CliQueryOverride = _ => throw new AssertFailedException("The command line must not start while the window answers.");
        ArkeProtocol.ExeOverride = _ => @"C:\Arke\arke.exe";

        Assert.AreEqual(EmptyState, ArkeProtocol.Query(0x1234, null));
    }

    [TestMethod]
    public void AFailedWindowMessageFallsBackToTheCommandLine()
    {
        var calls = new List<string>();
        ArkeProtocol.WmQueryOverride = _ => null;
        ArkeProtocol.CliQueryOverride = exe => { calls.Add(exe); return EmptyState; };
        ArkeProtocol.ExeOverride = _ => @"C:\Arke\arke.exe";

        Assert.AreEqual(EmptyState, ArkeProtocol.Query(0x1234, null));
        CollectionAssert.AreEqual(new[] { @"C:\Arke\arke.exe" }, calls);
    }

    [TestMethod]
    public void NoWindowAndNoExecutableYieldNoQueryAtAll()
    {
        ArkeProtocol.WmQueryOverride = _ => throw new AssertFailedException("There is no window to message.");
        ArkeProtocol.CliQueryOverride = _ => throw new AssertFailedException("No executable was discovered.");
        ArkeProtocol.ExeOverride = _ => null;

        Assert.IsNull(ArkeProtocol.Query(0, null));
    }

    [TestMethod]
    public void TheWindowImageIsAlwaysTrustedForTheFallback()
    {
        Assert.AreEqual(@"D:\Tools\arke\arke.exe", ArkeProtocol.ResolveExe(@"D:\Tools\arke\arke.exe"));
    }

    [TestMethod]
    public void ActiveFolder_PlumbsTheStateReplyThroughTheWindow()
    {
        const string state = """
            {"v":1,"windows":[{"hwnd":"0x1A2B3C","active":true,"tabs":[
                {"active":true,"panes":[{"active":true,"location":{"kind":"folder","path":"D:\\Work"}}]}]}]}
            """;
        ArkeProtocol.WmQueryOverride = _ => state;
        ArkeProtocol.ExeOverride = _ => throw new AssertFailedException("The window answered; the command line must stay out.");

        var window = new ArkeWindow(0x1A2B3C, 4242, @"C:\Arke\arke.exe");
        Assert.AreEqual(@"D:\Work", ArkeProtocol.ActiveFolder(window));
    }
}
