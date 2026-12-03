using System.Runtime.InteropServices;
using System.Text;

namespace Lertaro.Plugins.Arke.Win32;

// Arke's documented WM_COPYDATA integration (docs/integration.md): one request, one reply, no process
// is started. Arke echoes its answer as a WM_COPYDATA back to the window passed as wParam, so the
// sender needs a short-lived message-only window that captures the reply while the blocking call still
// parks this thread inside it.
internal static class WmQuery
{
    private const uint WM_COPYDATA = 0x004A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint MSGFLT_ALLOW = 1;
    private const int QueryTimeoutMs = 1000;

    // dwData Arke answers with: the ASCII letters "ARKE" packed as one 32-bit value.
    private static readonly IntPtr ArkeMagic = new(0x454B5241);

    // A `state` reply without selections is small; refuse anything that looks like a stuck dump.
    private const int ReplyCapBytes = 1024 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int w, int h, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    // The A/W entry points: the plain name could bind to the ANSI variant on some platforms.
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, ref COPYDATASTRUCT lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr lpfpty);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private static readonly IntPtr HwndMessage = new(-3);
    private const string WindowClassName = "LertaroArkeQueryWindow";

    private static readonly object _classLock = new();
    private static bool _classRegistered;
    private static WndProcDelegate? _wndProc; // kept alive so the native side never calls a collected delegate

    [ThreadStatic] private static string? _reply;

    /// <summary>Asks the Arke window for its global state. Null when it is gone, hung, or refuses to answer.</summary>
    public static string? Query(nint hwnd, string requestJson)
    {
        if (hwnd == 0) return null;
        // The nested reply only reaches a thread that pumps messages, so the possibly thread-pool caller
        // hands the query to a dedicated STA thread with its own bounded wait.
        return StaQueryHelper.Run<string?>(() => QueryCore(hwnd, requestJson), null);
    }

    private static string? QueryCore(nint hwnd, string requestJson)
    {
        EnsureClassRegistered();

        var receiver = CreateWindowExW(0, WindowClassName, null, 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (receiver == IntPtr.Zero) return null;

        // Arke normally runs at the user's integrity level; without this, UIPI silently drops its reply
        // to a (possibly elevated) Lertaro message-only window and the query just comes back empty.
        ChangeWindowMessageFilterEx(receiver, WM_COPYDATA, MSGFLT_ALLOW, IntPtr.Zero);

        try
        {
            _reply = null;
            var bytes = Encoding.UTF8.GetBytes(requestJson);
            // AllocHGlobal rather than a pinned array: a call that aborts must never leave Arke holding a
            // pointer the GC moved. (Same reasoning the Directory Opus adapter documents for its buffer.)
            var buffer = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                var cds = new COPYDATASTRUCT
                {
                    dwData = ArkeMagic,
                    cbData = bytes.Length,
                    lpData = buffer
                };
                // Arke answers while it handles the message and returns TRUE; a zero answer means it
                // aborted (hung under SMTO_ABORTIFHUNG, or a message it does not answer at all).
                if (SendMessageTimeout(hwnd, WM_COPYDATA, receiver, ref cds, SMTO_ABORTIFHUNG, QueryTimeoutMs, out _) == IntPtr.Zero)
                    return null;
                return string.IsNullOrEmpty(_reply) ? null : _reply;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            DestroyWindow(receiver);
        }
    }

    private static void EnsureClassRegistered()
    {
        lock (_classLock)
        {
            if (_classRegistered) return;
            _wndProc = QueryWndProc;
            var wc = new WNDCLASS
            {
                lpfnWndProc = _wndProc,
                hInstance = GetModuleHandle(null),
                lpszClassName = WindowClassName
            };
            RegisterClassW(ref wc);
            _classRegistered = true;
        }
    }

    private static IntPtr QueryWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_COPYDATA)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            // Arke answers with UTF-8 and no terminating NUL; other dwData values belong to other tools.
            if (cds.dwData == ArkeMagic && cds.lpData != IntPtr.Zero && cds.cbData > 0 && cds.cbData <= ReplyCapBytes)
            {
                var bytes = new byte[cds.cbData];
                Marshal.Copy(cds.lpData, bytes, 0, bytes.Length);
                _reply = Encoding.UTF8.GetString(bytes);
            }
            return (IntPtr)1;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }
}
