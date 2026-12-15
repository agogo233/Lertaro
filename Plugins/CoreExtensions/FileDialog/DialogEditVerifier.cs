using System.Runtime.InteropServices;
using System.Text;
using Lertaro.PluginSdk;

namespace Lertaro.Plugins.CoreExtensions.FileDialog;

/// <summary>
/// Whether a path handed to a dialog's edit control actually arrived.
/// </summary>
/// <remarks>
/// UIPI discards messages sent from a lower-integrity process to a higher-integrity window with no error
/// anywhere: an elevated host, or its own Open/Save dialog. The senders cannot tell from
/// <c>SendMessage(WM_SETTEXT)</c>, so the only answer is to ask the control what it holds now -- an edit that
/// never received the message reads back empty, or keeps the text it had before.
/// </remarks>
internal static class DialogEditVerifier
{
    private const uint WM_GETTEXT = 0x000D;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    /// <summary>The control's current text, or null when it did not answer.</summary>
    public static string? ReadText(IntPtr edit)
    {
        // A dialog that shares its message pump with a render loop (GPUI apps such as quiet-md) can miss the
        // first answer window, so one bounded retry after a beat. Each failed attempt is logged with its
        // win32 error; a dialog that recovers during the retry stays quiet on that read.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) Thread.Sleep(150);
            var text = ReadTextOnce(edit);
            if (text != null) return text;
        }
        return null;
    }

    private static string? ReadTextOnce(IntPtr edit)
    {
        // WM_GETTEXT is marshalled by user32 itself, so the buffer stays in this process -- the opposite of
        // the app-private WM_USER+N messages, which need one allocated in the target.
        for (var capacity = 1024; capacity <= 65536; capacity *= 2)
        {
            var buffer = new StringBuilder(capacity);
            var result = SendMessageTimeout(edit, WM_GETTEXT, capacity, buffer, SMTO_ABORTIFHUNG, 600, out _);
            if (result == 0)
            {
                // 1460 (ERROR_TIMEOUT) is the 600ms budget running out; any other code means the thread did
                // not answer at all. Either way the caller gets no answer, and now with the reason named.
                Logger.Log($"[DialogEditVerifier] WM_GETTEXT to 0x{edit.ToInt64():x} gave up "
                    + $"(win32 error {Marshal.GetLastWin32Error()}).", LogLevel.Warn);
                return null;
            }
            if (result < capacity - 1) return buffer.ToString().TrimEnd('\0');
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="readBack"/> is the path that was asked for. A trailing separator is ignored on
    /// both sides: the adapters add one to a directory themselves, and a dialog is free to answer without it.
    /// Case is ignored because the dialog keeps whichever spelling of a drive or share the user typed.
    /// </summary>
    public static bool Matches(string? readBack, string wanted) =>
        readBack != null
        && string.Equals(readBack.TrimEnd('\\'), wanted.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    internal static bool CanSubmit(IntPtr dialog, IntPtr edit, string path, Func<IntPtr> foregroundWindow)
    {
        if (!IsWindowEnabled(dialog) || !IsChild(dialog, edit) || !Matches(ReadText(edit), path))
            return false;

        return IsDialogForeground(dialog, foregroundWindow);
    }

    internal static bool IsDialogForeground(IntPtr dialog, Func<IntPtr> foregroundWindow)
    {
        if (!IsWindowEnabled(dialog)) return false;
        // The inline card is owned by its host dialog through GWL_HWNDPARENT. GetParent reports that
        // owner for child and WS_POPUP windows only, so fall back to GW_OWNER as well. Allow that
        // hand-off, but stop when the user has switched elsewhere; read the foreground after the
        // potentially blocking text read.
        var current = foregroundWindow();
        for (var depth = 0; depth < 32 && current != IntPtr.Zero; depth++)
        {
            if (current == dialog) return true;
            var next = GetParent(current);
            if (next == IntPtr.Zero || next == current)
                next = GetWindow(current, GW_OWNER);
            if (next == IntPtr.Zero || next == current) break;
            current = next;
        }
        return false;
    }

    private const uint GW_OWNER = 4;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
}
