using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Community.PowerToys.Run.Plugin.Everything;

public sealed record EverythingItem(string Name, string DirectoryPath, string FullPath, bool IsFolder);

public sealed record EverythingQueryResult(bool IsAvailable, IReadOnlyList<EverythingItem> Items);

/// <summary>
/// Zero-native-DLL IPC client for voidtools Everything using Win32 WM_COPYDATA
/// (EVERYTHING_IPC_COPYDATA_QUERY2W) and a dedicated message-only window (HWND_MESSAGE).
/// </summary>
public sealed class EverythingIpcClient : IDisposable
{
    private const uint WM_COPYDATA = 0x004A;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_QUIT = 0x0012;

    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

    private const uint EVERYTHING_IPC_COPYDATA_QUERY2W = 18;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_NAME = 0x00000001;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_PATH = 0x00000002;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_FULL_PATH_AND_NAME = 0x00000004;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_EXTENSION = 0x00000008;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_SIZE = 0x00000010;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_DATE_CREATED = 0x00000020;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_DATE_MODIFIED = 0x00000040;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_DATE_ACCESSED = 0x00000080;
    private const uint EVERYTHING_IPC_QUERY2_REQUEST_ATTRIBUTES = 0x00000100;

    private const uint EVERYTHING_IPC_FOLDER = 0x00000001;
    private const uint EVERYTHING_IPC_DRIVE = 0x00000002;
    private const uint EVERYTHING_IPC_SORT_NAME_ASCENDING = 1;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public UIntPtr dwData;
        public uint cbData;
        public IntPtr lpData;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW([In] ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        ref COPYDATASTRUCT lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private readonly object _queryLock = new();
    private readonly ManualResetEventSlim _windowReady = new(false);
    private readonly ManualResetEventSlim _replyReady = new(false);
    private readonly string _windowClassName;
    private readonly WndProcDelegate _wndProc;
    private readonly Thread _messageThread;

    private IntPtr _replyHwnd;
    private uint _replySequence = 0x5000;
    private uint _activeReplyId;
    private List<EverythingItem>? _pendingItems;
    private bool _disposed;

    public EverythingIpcClient()
    {
        _windowClassName = $"PowerLessToy_EverythingIpc_{Guid.NewGuid():N}";
        _wndProc = WndProc;

        _messageThread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "EverythingIpc-MessageWindow"
        };
        _messageThread.SetApartmentState(ApartmentState.STA);
        _messageThread.Start();

        _windowReady.Wait(2000);
    }

    public static IntPtr FindEverythingWindow()
    {
        IntPtr hWnd = FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null);
        if (hWnd != IntPtr.Zero) return hWnd;

        return FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)", null);
    }

    public bool IsEverythingRunning()
    {
        return FindEverythingWindow() != IntPtr.Zero;
    }

    public EverythingQueryResult Query(string searchText, int maxResults = 25, int timeoutMs = 1500)
    {
        if (_disposed) return new EverythingQueryResult(false, Array.Empty<EverythingItem>());

        IntPtr everythingHwnd = FindEverythingWindow();
        if (everythingHwnd == IntPtr.Zero)
        {
            return new EverythingQueryResult(false, Array.Empty<EverythingItem>());
        }

        if (string.IsNullOrWhiteSpace(searchText))
        {
            return new EverythingQueryResult(true, Array.Empty<EverythingItem>());
        }

        if (_replyHwnd == IntPtr.Zero)
        {
            return new EverythingQueryResult(true, Array.Empty<EverythingItem>());
        }

        lock (_queryLock)
        {
            if (_disposed) return new EverythingQueryResult(false, Array.Empty<EverythingItem>());

            uint replyId = unchecked(++_replySequence);
            if (replyId == 0) replyId = unchecked(++_replySequence);

            _activeReplyId = replyId;
            _pendingItems = null;
            _replyReady.Reset();

            byte[] searchBytes = Encoding.Unicode.GetBytes(searchText + "\0");
            const int headerSize = 28; // 7 * DWORD (EVERYTHING_IPC_QUERY2)
            byte[] payload = new byte[headerSize + searchBytes.Length];

            uint requestFlags = EVERYTHING_IPC_QUERY2_REQUEST_NAME
                              | EVERYTHING_IPC_QUERY2_REQUEST_PATH
                              | EVERYTHING_IPC_QUERY2_REQUEST_ATTRIBUTES;

            WriteUInt32(payload, 0, unchecked((uint)_replyHwnd.ToInt64()));
            WriteUInt32(payload, 4, replyId);
            WriteUInt32(payload, 8, 0); // search_flags
            WriteUInt32(payload, 12, 0); // offset
            WriteUInt32(payload, 16, (uint)Math.Max(1, maxResults));
            WriteUInt32(payload, 20, requestFlags);
            WriteUInt32(payload, 24, EVERYTHING_IPC_SORT_NAME_ASCENDING);
            Buffer.BlockCopy(searchBytes, 0, payload, headerSize, searchBytes.Length);

            IntPtr bufferPtr = Marshal.AllocHGlobal(payload.Length);
            try
            {
                Marshal.Copy(payload, 0, bufferPtr, payload.Length);

                var cds = new COPYDATASTRUCT
                {
                    dwData = new UIntPtr(EVERYTHING_IPC_COPYDATA_QUERY2W),
                    cbData = (uint)payload.Length,
                    lpData = bufferPtr
                };

                IntPtr sendResult = SendMessageTimeoutW(
                    everythingHwnd,
                    WM_COPYDATA,
                    _replyHwnd,
                    ref cds,
                    SMTO_ABORTIFHUNG,
                    (uint)timeoutMs,
                    out _);

                if (sendResult == IntPtr.Zero)
                {
                    return new EverythingQueryResult(FindEverythingWindow() != IntPtr.Zero, Array.Empty<EverythingItem>());
                }

                if (_replyReady.Wait(timeoutMs))
                {
                    return new EverythingQueryResult(true, _pendingItems ?? new List<EverythingItem>());
                }

                return new EverythingQueryResult(true, Array.Empty<EverythingItem>());
            }
            finally
            {
                _activeReplyId = 0;
                Marshal.FreeHGlobal(bufferPtr);
            }
        }
    }

    private void MessageLoop()
    {
        IntPtr hInstance = GetModuleHandleW(null);
        var wndClass = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = _wndProc,
            hInstance = hInstance,
            lpszClassName = _windowClassName
        };

        ushort atom = RegisterClassExW(ref wndClass);
        if (atom != 0)
        {
            _replyHwnd = CreateWindowExW(
                0,
                _windowClassName,
                "PowerLessToyEverythingReply",
                0,
                0, 0, 0, 0,
                HWND_MESSAGE,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);
        }

        _windowReady.Set();

        if (_replyHwnd == IntPtr.Zero)
        {
            return;
        }

        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        UnregisterClassW(_windowClassName, hInstance);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_COPYDATA && lParam != IntPtr.Zero)
        {
            try
            {
                var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
                uint replyId = unchecked((uint)cds.dwData.ToUInt64());

                if (replyId != 0 && replyId == _activeReplyId && cds.lpData != IntPtr.Zero && cds.cbData >= 20)
                {
                    byte[] data = new byte[(int)cds.cbData];
                    Marshal.Copy(cds.lpData, data, 0, data.Length);
                    _pendingItems = ParseList2(data);
                    _replyReady.Set();
                    return new IntPtr(1);
                }
            }
            catch
            {
                _pendingItems = new List<EverythingItem>();
                _replyReady.Set();
            }
        }
        else if (msg == WM_CLOSE)
        {
            DestroyWindow(hWnd);
            return IntPtr.Zero;
        }
        else if (msg == WM_DESTROY)
        {
            _replyHwnd = IntPtr.Zero;
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static List<EverythingItem> ParseList2(byte[] data)
    {
        var results = new List<EverythingItem>();
        if (data.Length < 20) return results;

        uint numItems = BitConverter.ToUInt32(data, 4);
        uint requestFlags = BitConverter.ToUInt32(data, 12);

        const int listHeaderSize = 20;
        const int itemHeaderSize = 8;

        int maxSafeItems = Math.Min((int)numItems, (data.Length - listHeaderSize) / itemHeaderSize);
        for (int i = 0; i < maxSafeItems; i++)
        {
            int itemPos = listHeaderSize + i * itemHeaderSize;
            uint itemFlags = BitConverter.ToUInt32(data, itemPos);
            uint dataOffset = BitConverter.ToUInt32(data, itemPos + 4);

            if (dataOffset >= data.Length) continue;

            int cursor = (int)dataOffset;
            string name = string.Empty;
            string dirPath = string.Empty;
            string fullPathOverride = string.Empty;
            bool isFolder = (itemFlags & (EVERYTHING_IPC_FOLDER | EVERYTHING_IPC_DRIVE)) != 0;

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_NAME) != 0)
            {
                if (!TryReadLengthPrefixedUnicode(data, ref cursor, out name)) continue;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_PATH) != 0)
            {
                if (!TryReadLengthPrefixedUnicode(data, ref cursor, out dirPath)) continue;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_FULL_PATH_AND_NAME) != 0)
            {
                if (!TryReadLengthPrefixedUnicode(data, ref cursor, out fullPathOverride)) continue;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_EXTENSION) != 0)
            {
                if (!TryReadLengthPrefixedUnicode(data, ref cursor, out _)) continue;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_SIZE) != 0)
            {
                if (cursor + 8 > data.Length) continue;
                cursor += 8;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_DATE_CREATED) != 0)
            {
                if (cursor + 8 > data.Length) continue;
                cursor += 8;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_DATE_MODIFIED) != 0)
            {
                if (cursor + 8 > data.Length) continue;
                cursor += 8;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_DATE_ACCESSED) != 0)
            {
                if (cursor + 8 > data.Length) continue;
                cursor += 8;
            }

            if ((requestFlags & EVERYTHING_IPC_QUERY2_REQUEST_ATTRIBUTES) != 0 && cursor + 4 <= data.Length)
            {
                uint attrs = BitConverter.ToUInt32(data, cursor);
                if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    isFolder = true;
                }
            }

            string fullPath = !string.IsNullOrEmpty(fullPathOverride)
                ? fullPathOverride
                : (string.IsNullOrEmpty(dirPath) ? name : Path.Combine(dirPath, name));

            if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(fullPath))
            {
                name = Path.GetFileName(fullPath.TrimEnd('\\'));
                if (string.IsNullOrEmpty(name)) name = fullPath;
            }

            if (!string.IsNullOrEmpty(fullPath))
            {
                results.Add(new EverythingItem(name, dirPath, fullPath, isFolder));
            }
        }

        return results;
    }

    private static bool TryReadLengthPrefixedUnicode(byte[] data, ref int cursor, out string value)
    {
        value = string.Empty;
        if (cursor + 4 > data.Length) return false;

        uint charLen = BitConverter.ToUInt32(data, cursor);
        cursor += 4;

        long byteLenWithNull = ((long)charLen + 1) * 2;
        if (byteLenWithNull < 2 || cursor + byteLenWithNull > data.Length) return false;

        value = charLen > 0
            ? Encoding.Unicode.GetString(data, cursor, (int)(charLen * 2))
            : string.Empty;
        cursor += (int)byteLenWithNull;
        return true;
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        IntPtr hwnd = _replyHwnd;
        if (hwnd != IntPtr.Zero)
        {
            PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            _messageThread.Join(1000);
        }

        _replyReady.Set();
        _windowReady.Dispose();
        _replyReady.Dispose();
    }
}
