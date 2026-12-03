using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;

namespace Lertaro.Plugins.Arke.Tests;

[TestClass]
public sealed class ArkeStateParserTests
{
    private const string State = """
        {
          "v": 1,
          "windows": [
            {
              "hwnd": "0x1A2B3C",
              "active": true,
              "tabs": [
                {
                  "active": true,
                  "panes": [
                    { "active": true, "location": { "kind": "folder", "path": "D:\\Work" } },
                    { "active": false, "location": { "kind": "search", "query": "report" } }
                  ]
                },
                {
                  "active": false,
                  "panes": [
                    { "active": true, "location": { "kind": "folder", "path": "E:\\Backup" } }
                  ]
                }
              ]
            },
            {
              "hwnd": "0x55",
              "active": false,
              "tabs": [
                {
                  "active": true,
                  "panes": [
                    { "active": true, "location": { "kind": "home" } }
                  ]
                }
              ]
            }
          ]
        }
        """;

    [TestMethod]
    public void ActiveFolder_ReadsTheActivePaneOfTheQueriedWindow()
    {
        Assert.AreEqual(@"D:\Work", ArkeStateParser.ActiveFolder(State, 0x1A2B3C));
    }

    [TestMethod]
    public void ActiveFolder_FallsBackToFrontmostWhenTheWindowIsGone()
    {
        Assert.AreEqual(@"D:\Work", ArkeStateParser.ActiveFolder(State, 0x9999));
    }

    [TestMethod]
    public void ActiveFolder_IgnoresInactiveTabsAndNonFolderPanes()
    {
        const string json = """
            {
              "v": 1,
              "windows": [
                {
                  "hwnd": "0x7",
                  "active": true,
                  "tabs": [
                    {
                      "active": true,
                      "panes": [
                        { "active": true, "location": { "kind": "home" } },
                        { "active": false, "location": { "kind": "folder", "path": "D:\\Never" } }
                      ]
                    }
                  ]
                }
              ]
            }
            """;
        Assert.IsNull(ArkeStateParser.ActiveFolder(json, 0x7));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("not json")]
    [DataRow("""{"v":1}""")]
    [DataRow("""{"v":1,"windows":[]}""")]
    public void ActiveFolder_EmptyOrBrokenStateYieldsNull(string? json)
    {
        Assert.IsNull(ArkeStateParser.ActiveFolder(json, 1));
    }

    [TestMethod]
    public void ActiveFolder_RejectsRelativePaths()
    {
        const string json = """{"v":1,"windows":[{"hwnd":"0x1","active":true,"tabs":[{"active":true,"panes":[{"active":true,"location":{"kind":"folder","path":"work"}}]}]}]}""";
        Assert.IsNull(ArkeStateParser.ActiveFolder(json, 1));
    }

    [TestMethod]
    public void OpenedFolders_ExpandsTabsPanesAndKeepsUncCjkAndSpacePaths()
    {
        const string json = """
            {
              "v": 1,
              "windows": [
                {
                  "hwnd": "0x1",
                  "active": true,
                  "tabs": [
                    { "active": true, "panes": [ { "active": true, "location": { "kind": "folder", "path": "D:\\My Work" } } ] },
                    { "active": false, "panes": [
                        { "active": true, "location": { "kind": "folder", "path": "\\\\server\\share" } },
                        { "active": false, "location": { "kind": "folder", "path": "D:\\资料" } }
                    ] }
                  ]
                },
                {
                  "hwnd": "0x2",
                  "active": false,
                  "tabs": [
                    { "active": true, "panes": [ { "active": true, "location": { "kind": "recycle_bin" } } ] }
                  ]
                }
              ]
            }
            """;
        CollectionAssert.AreEqual(
            new[] { new OpenedFolder(@"D:\My Work", 0x1), new OpenedFolder(@"\\server\share", 0x1), new OpenedFolder(@"D:\资料", 0x1) },
            ArkeStateParser.OpenedFolders(json).ToArray());
    }

    [TestMethod]
    public void OpenedFolders_PutsTheActivePaneOfTheActiveTabFirst()
    {
        const string json = """
            {
              "v": 1,
              "windows": [
                {
                  "hwnd": "0x1",
                  "active": true,
                  "tabs": [
                    { "active": false, "panes": [ { "active": true, "location": { "kind": "folder", "path": "D:\\First" } } ] },
                    { "active": true, "panes": [
                        { "active": false, "location": { "kind": "folder", "path": "D:\\Left" } },
                        { "active": true, "location": { "kind": "folder", "path": "D:\\Current" } }
                    ] }
                  ]
                }
              ]
            }
            """;
        // The active tab is second and its active pane is its right half: the folder being looked at
        // still leads the window's entries, and every other entry keeps the order Arke reported it in.
        CollectionAssert.AreEqual(
            new[] { new OpenedFolder(@"D:\Current", 0x1), new OpenedFolder(@"D:\First", 0x1), new OpenedFolder(@"D:\Left", 0x1) },
            ArkeStateParser.OpenedFolders(json).ToArray());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("oops")]
    [DataRow("""{"v":1}""")]
    [DataRow("""{"v":1,"windows":[]}""")]
    public void OpenedFolders_EmptyOrBrokenStateYieldsNothing(string? json)
    {
        Assert.IsEmpty(ArkeStateParser.OpenedFolders(json));
    }

    [TestMethod]
    public void OpenedFolders_SkipsWindowsWithoutAReadableHandle()
    {
        const string json = """{"v":1,"windows":[{"hwnd":"zz","tabs":[{"active":true,"panes":[{"active":true,"location":{"kind":"folder","path":"C:\\X"}}]}]}]}""";
        Assert.IsEmpty(ArkeStateParser.OpenedFolders(json));
    }

    [TestMethod]
    [DataRow("0x1A2B3C", true, 0x1A2B3C)]
    [DataRow("1A2B3C", true, 0x1A2B3C)]
    [DataRow("0xFFFFFFFF", true, -1)]
    [DataRow(null, false, 0)]
    [DataRow("", false, 0)]
    [DataRow("zz", false, 0)]
    public void HwndParsing_AcceptsHexStrings(string? raw, bool expected, long value)
    {
        var parsed = ArkeStateParser.TryParseHwnd(raw, out var hwnd);
        if (expected)
        {
            Assert.IsTrue(parsed);
            Assert.AreEqual(value, hwnd.ToInt64());
        }
        else
        {
            Assert.IsFalse(parsed);
        }
    }
}
