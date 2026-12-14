using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Lertaro.PluginSdk;

namespace Lertaro.Plugins.CoreExtensions.FileDialog;

internal static class StandardDialogNavigation
{
    internal static bool Navigate(nint dialog, nint name, string path, bool folder, Action waitForEdit,
        Func<nint> foreground, Func<nint, string?> currentPath)
    {
        var original = name == 0 ? null : DialogEditVerifier.ReadText(name);
        if (name != 0 && original == null)
        {
            Logger.Log($"[StandardDialogNavigation] Refused to navigate: the name field 0x{name.ToInt64():x} of "
                + $"0x{dialog.ToInt64():x} did not answer WM_GETTEXT; its thread may be busy or hung.", LogLevel.Warn);
            return false;
        }

        bool Active() => DialogEditVerifier.IsDialogForeground(dialog, foreground);
        bool Arrived() => DialogEditVerifier.Matches(currentPath(dialog), path);
        bool NamePreserved() => name == 0 || IsChild(dialog, name) && DialogEditVerifier.ReadText(name) == original;

        if (folder)
        {
            var band = StandardFileDialogAdapter.FindDescendantByClass(dialog, "Address Band Root");
            if (band != 0)
            {
                nint AddressEdit() => StandardFileDialogAdapter.FindDescendantByClass(band, "Edit");
                if (!IsWindowVisible(AddressEdit()))
                {
                    if (!Active() || !PostKey(dialog, 0x73))
                    {
                        Logger.Log($"[StandardDialogNavigation] Refused to navigate: 0x{dialog.ToInt64():x} lost the "
                            + "foreground or would not accept the F4 that opens the address box.", LogLevel.Warn);
                        return false;
                    }
                    if (!WaitFor(() => IsWindowVisible(AddressEdit()), Active, 500))
                    {
                        Logger.Log($"[StandardDialogNavigation] Refused to navigate: the address box of "
                            + $"0x{dialog.ToInt64():x} never opened after F4.", LogLevel.Warn);
                        return false;
                    }
                }
                var edit = AddressEdit();
                if (edit == 0 || !IsChild(dialog, edit) || !Active() || !NamePreserved())
                {
                    Logger.Log($"[StandardDialogNavigation] Refused to navigate: the address edit of "
                        + $"0x{dialog.ToInt64():x} is unusable or the name field changed while waiting.", LogLevel.Warn);
                    return false;
                }
                // Keep directory intent even if a network path disappears before the dialog reads it.
                var address = Path.EndsInDirectorySeparator(path) ? path : path + '\\';
                if (!SetText(edit, address) || !DialogEditVerifier.CanSubmit(dialog, edit, address, foreground)
                    || !IsWindowVisible(edit) || !PostKey(edit, 13))
                {
                    Logger.Log($"[StandardDialogNavigation] Refused to navigate: the address box of "
                        + $"0x{dialog.ToInt64():x} did not take '{address}'.", LogLevel.Warn);
                    return false;
                }
                if (!WaitFor(Arrived, Active, 2500) || !NamePreserved())
                {
                    Logger.Log($"[StandardDialogNavigation] Refused to navigate: 0x{dialog.ToInt64():x} never reached "
                        + $"'{path}', or the name field changed while it did.", LogLevel.Warn);
                    return false;
                }
                return true;
            }
        }

        if (name == 0 || original == null || !Active() || !NamePreserved())
        {
            Logger.Log($"[StandardDialogNavigation] Refused to navigate: the name field of 0x{dialog.ToInt64():x} "
                + $"cannot take '{path}' (no field, no foreground, or its text changed).", LogLevel.Warn);
            return false;
        }
        var value = folder && !Path.EndsInDirectorySeparator(path) ? path + '\\' : path;
        if (!Send(name, 0x00B0, 0, 0, out var selection)) return false; // EM_GETSEL
        if (!SetText(name, value))
        {
            Logger.Log($"[StandardDialogNavigation] Refused to navigate: the name field of 0x{dialog.ToInt64():x} "
                + $"did not take '{value}'.", LogLevel.Warn);
            return false;
        }
        var restore = folder;
        try
        {
            waitForEdit();
            if (!DialogEditVerifier.CanSubmit(dialog, name, value, foreground))
            {
                Logger.Log($"[StandardDialogNavigation] Refused to navigate: 0x{dialog.ToInt64():x} does not hold "
                    + $"'{value}' in its name field anymore.", LogLevel.Warn);
                return false;
            }
            if (!folder)
            {
                // The modal dialog routes Return through its focused control.
                if (!Send(dialog, 0x0028, name, 1, out _)) return false; // WM_NEXTDLGCTL
                if (!DialogEditVerifier.CanSubmit(dialog, name, value, foreground) || !PostKey(name, 13))
                {
                    Logger.Log($"[StandardDialogNavigation] Refused to navigate: the Enter for '{value}' never "
                        + $"left the name field of 0x{dialog.ToInt64():x}.", LogLevel.Warn);
                    return false;
                }
                return true;
            }

            // Deliver the directory submission synchronously. A queued Enter could arrive after
            // cleanup and submit the restored document name. A timed-out delivery is indeterminate.
            restore = false;
            if (!Send(dialog, 0x0111, 1, 0, out _))
            {
                Logger.Log($"[StandardDialogNavigation] Refused to navigate: 0x{dialog.ToInt64():x} would not "
                    + $"accept the IDOK that commits '{path}'.", LogLevel.Warn);
                return false;
            }
            restore = true;
            if (!WaitFor(Arrived, Active, 2500)) return false;
        }
        finally
        {
            if (restore)
                RestoreName(dialog, name, value, original, selection);
        }
        return NamePreserved();
    }

    private static void RestoreName(nint dialog, nint name, string temporaryPath, string original, nint selection)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            // A user edit or a closed dialog ends our ownership of the field, including between attempts.
            if (!IsChild(dialog, name) || DialogEditVerifier.ReadText(name) != temporaryPath) return;
            SetText(name, original);
            if (IsChild(dialog, name) && DialogEditVerifier.ReadText(name) == original)
            {
                Send(name, 0x00B1, (int)selection & 0xffff, ((int)selection >> 16) & 0xffff, out _);
                return;
            }
        }
    }

    private static bool WaitFor(Func<bool> completed, Func<bool> active, int timeoutMs)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (!active()) return false;
            if (completed()) return true;
            Thread.Sleep(25);
        } while (timer.ElapsedMilliseconds < timeoutMs);
        Logger.Log("[StandardFileDialogAdapter] Timed out waiting for folder navigation.", LogLevel.Debug);
        return false;
    }

    private static bool PostKey(nint window, int key) =>
        PostMessageW(window, 0x100, key, 1) && PostMessageW(window, 0x101, key, unchecked((int)0xc0000001));

    private static bool SetText(nint edit, string value) =>
        SendMessageTimeoutW(edit, 0x000C, 0, value, 2, 300, out var accepted) != 0 && accepted != 0;

    private static bool Send(nint window, uint msg, nint wp, nint lp, out nint result) =>
        SendMessageTimeoutW(window, msg, wp, lp, 2, 500, out result) != 0;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(nint window, uint msg, nint wp, nint lp);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint window, uint msg, nint wp, nint lp, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint window, uint msg, nint wp, string text, uint flags, uint timeout, out nint result);
}
