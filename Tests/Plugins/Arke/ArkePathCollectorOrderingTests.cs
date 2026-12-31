using System.Text.Json;
using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;

namespace Lertaro.Plugins.Arke.Tests;

[TestClass]
public sealed class ArkePathCollectorOrderingTests
{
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

        var state = JsonSerializer.Deserialize<ArkeApi.State>(json, JsonSerializerOptions.Web);

        // The active tab is second and its active pane is its right half: the folder being looked at
        // still leads the window's entries, and every other entry keeps the order Arke reported it in.
        CollectionAssert.AreEqual(
            new[] { new OpenedFolder(@"D:\Current", 0x1), new OpenedFolder(@"D:\First", 0x1), new OpenedFolder(@"D:\Left", 0x1) },
            ArkePathCollector.Folders(state, 0).ToArray());
    }
}
