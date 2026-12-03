using System.Globalization;
using System.IO;
using System.Text.Json;
using Lertaro.PluginSdk.Abstractions.Plugins.WindowAdapters;

namespace Lertaro.Plugins.Arke;

// Parses the `state` reply of Arke's JSON integration API (docs/integration.md). Only the read-only
// parts the path-awareness features need: the queried window's active-pane folder, and every folder
// its tabs expose. Selections, command ids and remote locations are intentionally ignored.
internal static class ArkeStateParser
{
    /// <summary>Arke answers with UTF-8 JSON whose `windows` array runs front to back in Z order.</summary>
    internal static bool IsPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.IndexOfAny(['\0', '\r', '\n']) < 0
        && Path.IsPathFullyQualified(path);

    /// <summary>Handles arrive as hex strings ("0x1A2B3C"); window handles are 32-bit either way.</summary>
    internal static bool TryParseHwnd(string? raw, out nint hwnd)
    {
        hwnd = 0;
        if (string.IsNullOrEmpty(raw)) return false;
        var text = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
        if (!ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            || value > 0xFFFFFFFFUL)
            return false;
        hwnd = (nint)(int)value;
        return true;
    }

    // Only `folder` locations carry a usable path; home, search, recycle bin and other pages mean "no folder".
    internal static string? FolderPath(JsonElement location)
    {
        if (location.ValueKind != JsonValueKind.Object
            || !location.TryGetProperty("kind", out var kind) || kind.GetString() != "folder"
            || !location.TryGetProperty("path", out var path))
            return null;
        var folder = path.GetString();
        return IsPath(folder) ? folder : null;
    }

    /// <summary>
    /// The folder the queried window is showing: its active tab's active pane, when that pane is a folder.
    /// A target that no longer exists falls back to the frontmost window, the one Arke's own commands act on.
    /// </summary>
    internal static string? ActiveFolder(string? stateJson, nint targetHwnd)
    {
        if (!TryParseWindows(stateJson, out var windows)) return null;
        var window = PickWindow(windows, targetHwnd);
        var pane = FirstFlagged(FirstFlagged(window, "tabs"), "panes");
        return pane.ValueKind == JsonValueKind.Object && pane.TryGetProperty("location", out var location)
            ? FolderPath(location)
            : null;
    }

    /// <summary>
    /// Every folder path exposed by any tab pane of any window, tagged with that window's handle.
    /// The active tab's active pane -- the folder the user is looking at -- is reported first, so the
    /// opened-folder list keeps that entry as its leading row.
    /// </summary>
    internal static IReadOnlyList<OpenedFolder> OpenedFolders(string? stateJson)
    {
        var folders = new List<OpenedFolder>();
        if (!TryParseWindows(stateJson, out var windows)) return folders;
        foreach (var window in windows.EnumerateArray())
        {
            if (window.ValueKind != JsonValueKind.Object
                || !window.TryGetProperty("hwnd", out var handle)
                || !TryParseHwnd(handle.GetString(), out var hwnd))
                continue;
            var reported = new List<(string Path, bool Current)>();
            foreach (var tab in EnumerateArray(window, "tabs"))
            {
                var tabActive = IsFlagged(tab, "active");
                foreach (var pane in EnumerateArray(tab, "panes"))
                {
                    var path = pane.ValueKind == JsonValueKind.Object && pane.TryGetProperty("location", out var location)
                        ? FolderPath(location)
                        : null;
                    if (path != null)
                        reported.Add((path, tabActive && IsFlagged(pane, "active")));
                }
            }
            // LINQ's OrderByDescending is stable: the active folder goes first, every other entry
            // keeps the order Arke reported it in.
            foreach (var (path, _) in reported.OrderByDescending(entry => entry.Current))
                folders.Add(new OpenedFolder(path, hwnd));
        }
        return folders;
    }

    // The active pane of the active tab: exactly one tab and one pane per level carry "active": true.
    private static JsonElement FirstFlagged(JsonElement parent, string child)
    {
        JsonElement first = default;
        foreach (var item in EnumerateArray(parent, child))
        {
            first = item;
            if (IsFlagged(item, "active"))
                return item;
        }
        return first;
    }

    private static bool IsFlagged(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;

    private static JsonElement PickWindow(JsonElement windows, nint targetHwnd)
    {
        JsonElement first = default;
        foreach (var window in windows.EnumerateArray())
        {
            first = window;
            if (targetHwnd != 0
                && window.ValueKind == JsonValueKind.Object
                && window.TryGetProperty("hwnd", out var handle)
                && TryParseHwnd(handle.GetString(), out var value)
                && value == targetHwnd)
                return window;
        }
        return first;
    }

    private static IEnumerable<JsonElement> EnumerateArray(JsonElement parent, string child)
        => parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(child, out var value)
            && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : Array.Empty<JsonElement>();

    private static bool TryParseWindows(string? stateJson, out JsonElement windows)
    {
        windows = default;
        if (string.IsNullOrWhiteSpace(stateJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(stateJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("windows", out var value)
                && value.ValueKind == JsonValueKind.Array)
            {
                // Clone: the document is disposed on scope exit but the caller keeps using the element.
                windows = value.Clone();
                return true;
            }
        }
        catch (JsonException)
        {
            // Not the integration format (a broken or busy Arke) -- no folders, no crash.
        }
        return false;
    }
}
