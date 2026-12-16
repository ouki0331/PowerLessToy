using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace Community.PowerToys.Run.Plugin.NotifyPosition;

#region COM Interface Definitions
internal static class VirtualDesktopGuids
{
    public static readonly Guid CLSID_ImmersiveShell = new Guid("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    public static readonly Guid CLSID_VirtualDesktopManagerInternal = new Guid("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9")]
internal interface IObjectArray
{
    void GetCount(out int count);
    void GetAt(int index, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object obj);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
internal interface IServiceProvider10
{
    [return: MarshalAs(UnmanagedType.IUnknown)]
    object QueryService(ref Guid service, ref Guid riid);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("3F07F4BE-B107-441A-AF0F-39D82529072C")] // Windows 11 22H2 / 23H2 / 24H2
internal interface IVirtualDesktop
{
    bool IsViewVisible(object view);
    Guid GetId();
    [return: MarshalAs(UnmanagedType.HString)]
    string GetName();
    [return: MarshalAs(UnmanagedType.HString)]
    string GetWallpaperPath();
    bool IsRemote();
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("53F5CA0B-158F-4124-900C-057158060B27")] // Windows 11 22H2 / 23H2 / 24H2
internal interface IVirtualDesktopManagerInternal
{
    int GetCount();
    void MoveViewToDesktop(object view, IVirtualDesktop desktop);
    bool CanViewMoveDesktops(object view);
    IVirtualDesktop GetCurrentDesktop();
    void GetDesktops(out IObjectArray desktops);
    [PreserveSig]
    int GetAdjacentDesktop(IVirtualDesktop from, int direction, out IVirtualDesktop desktop);
    void SwitchDesktop(IVirtualDesktop desktop);
    void SwitchDesktopAndMoveForegroundView(IVirtualDesktop desktop);
    IVirtualDesktop CreateDesktop();
    void MoveDesktop(IVirtualDesktop desktop, int nIndex);
    void RemoveDesktop(IVirtualDesktop desktop, IVirtualDesktop fallback);
    IVirtualDesktop FindDesktop(ref Guid desktopid);
    void GetDesktopSwitchIncludeExcludeViews(IVirtualDesktop desktop, out IObjectArray unknown1, out IObjectArray unknown2);
    void SetDesktopName(IVirtualDesktop desktop, [MarshalAs(UnmanagedType.HString)] string name);
    void SetDesktopWallpaper(IVirtualDesktop desktop, [MarshalAs(UnmanagedType.HString)] string path);
    void UpdateWallpaperPathForAllDesktops([MarshalAs(UnmanagedType.HString)] string path);
    void CopyDesktopState(object pView0, object pView1);
    void CreateRemoteDesktop([MarshalAs(UnmanagedType.HString)] string path, out IVirtualDesktop desktop);
    void SwitchRemoteDesktop(IVirtualDesktop desktop, IntPtr switchtype);
    void SwitchDesktopWithAnimation(IVirtualDesktop desktop);
    void GetLastActiveDesktop(out IVirtualDesktop desktop);
    void WaitForAnimationToComplete();
}
#endregion

/// <summary>
/// Windows 仮想デスクトップ循環切替マネージャー (Virtual Desktop Loop Manager)
/// Win + Ctrl + Left / Right の端（端点）における循環（ラップアラウンド）切替を実現します。
/// </summary>
public class VirtualDesktopLoopManager : IDisposable
{
    #region Win32 P/Invoke
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_QUIT = 0x0012;

    private const int VK_LEFT = 0x25;
    private const int VK_RIGHT = 0x27;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12; // Alt
    private const int VK_SHIFT = 0x10;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private const uint LLKHF_INJECTED = 0x10;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern bool GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint Msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    #endregion

    private readonly object _lifecycleLock = new();
    private BlockingCollection<int>? _switchQueue;
    private Thread? _comWorkerThread;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _hookId = IntPtr.Zero;
    private LowLevelKeyboardProc? _proc;
    private long _lastSwitchTick;
    private bool _disposed;

    // Exclusively owned and accessed on _comWorkerThread
    private IVirtualDesktopManagerInternal? _managerInternal;
    private bool _comInitAttempted;

    public bool IsRunning => _hookId != IntPtr.Zero;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || IsRunning) return;

            _switchQueue = new BlockingCollection<int>(boundedCapacity: 8);
            StartComWorkerThread(_switchQueue);

            _proc = HookCallback;
            var readyEvent = new ManualResetEventSlim(false);

            _hookThread = new Thread(() =>
            {
                _hookThreadId = GetCurrentThreadId();
                using var curProcess = Process.GetCurrentProcess();
                using var curModule = curProcess.MainModule;
                IntPtr moduleHandle = curModule?.ModuleName != null ? GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;

                _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, moduleHandle, 0);
                readyEvent.Set();

                if (_hookId == IntPtr.Zero)
                {
                    Debug.WriteLine($"[VirtualDesktopLoop] Failed to install keyboard hook. Error: {Marshal.GetLastWin32Error()}");
                    return;
                }

                Debug.WriteLine("[VirtualDesktopLoop] Keyboard hook successfully installed.");

                while (!_disposed && GetMessage(out MSG msg, IntPtr.Zero, 0, 0))
                {
                    if (msg.message == WM_QUIT) break;
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                if (_hookId != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hookId);
                    _hookId = IntPtr.Zero;
                }
            });

            _hookThread.IsBackground = true;
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Name = "VirtualDesktopLoop-Hook";
            _hookThread.Start();

            readyEvent.Wait(2000);
            readyEvent.Dispose();
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (_hookThreadId != 0)
            {
                PostThreadMessage(_hookThreadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
                _hookThread?.Join(1000);
                _hookThread = null;
                _hookThreadId = 0;
            }

            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }

            if (_switchQueue != null)
            {
                try
                {
                    _switchQueue.CompleteAdding();
                }
                catch { }

                _comWorkerThread?.Join(1500);
                _switchQueue.Dispose();
                _switchQueue = null;
                _comWorkerThread = null;
            }

            Debug.WriteLine("[VirtualDesktopLoop] Keyboard hook stopped.");
        }
    }

    private void StartComWorkerThread(BlockingCollection<int> queue)
    {
        _comWorkerThread = new Thread(() =>
        {
            // Initialize and use _managerInternal exclusively on this single dedicated STA thread
            EnsureComInitializedOnWorkerThread();

            try
            {
                foreach (int directionVk in queue.GetConsumingEnumerable())
                {
                    try
                    {
                        if (directionVk == VK_RIGHT)
                        {
                            HandleSwitchRightOnWorker();
                        }
                        else if (directionVk == VK_LEFT)
                        {
                            HandleSwitchLeftOnWorker();
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[VirtualDesktopLoop] Worker switch failed: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (_managerInternal != null && Marshal.IsComObject(_managerInternal))
                {
                    try { Marshal.ReleaseComObject(_managerInternal); } catch { }
                }
                _managerInternal = null;
                _comInitAttempted = false;
            }
        });

        _comWorkerThread.IsBackground = true;
        _comWorkerThread.SetApartmentState(ApartmentState.STA);
        _comWorkerThread.Name = "VirtualDesktopLoop-ComWorker";
        _comWorkerThread.Start();
    }

    private void EnsureComInitializedOnWorkerThread()
    {
        if (_comInitAttempted) return;
        _comInitAttempted = true;

        try
        {
            var shellType = Type.GetTypeFromCLSID(VirtualDesktopGuids.CLSID_ImmersiveShell);
            if (shellType == null) return;

            var shell = (IServiceProvider10?)Activator.CreateInstance(shellType);
            if (shell == null) return;

            try
            {
                var serviceGuid = VirtualDesktopGuids.CLSID_VirtualDesktopManagerInternal;
                var riid = typeof(IVirtualDesktopManagerInternal).GUID;
                _managerInternal = (IVirtualDesktopManagerInternal?)shell.QueryService(ref serviceGuid, ref riid);
            }
            finally
            {
                if (Marshal.IsComObject(shell))
                {
                    try { Marshal.ReleaseComObject(shell); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VirtualDesktopLoop] COM initialization failed: {ex.Message}");
            _managerInternal = null;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            var kbd = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

            // Ignore injected keys (e.g., from FallbackKeySwitch) to prevent self-interception
            if ((kbd.flags & LLKHF_INJECTED) != 0)
            {
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            int vkCode = (int)kbd.vkCode;
            if (vkCode == VK_LEFT || vkCode == VK_RIGHT)
            {
                bool isWinDown = (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
                bool isCtrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                bool isAltDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                bool isShiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;

                // Win + Ctrl + Left / Right のみ対象（Alt や Shift が押されている場合は除外）
                if (isWinDown && isCtrlDown && !isAltDown && !isShiftDown)
                {
                    // Fast non-blocking registry check inside hook (never invoke COM here)
                    int count = GetDesktopCountFromRegistry();
                    if (count > 1)
                    {
                        int current = GetCurrentDesktopIndexFromRegistry();
                        bool atEdge = (vkCode == VK_RIGHT && current >= count - 1) ||
                                      (vkCode == VK_LEFT && current <= 0);

                        if (atEdge)
                        {
                            long now = Environment.TickCount64;
                            long last = Interlocked.Read(ref _lastSwitchTick);
                            if (now - last < 280)
                            {
                                return (IntPtr)1;
                            }

                            Interlocked.Exchange(ref _lastSwitchTick, now);
                            _switchQueue?.TryAdd(vkCode);
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void HandleSwitchRightOnWorker()
    {
        int count = GetDesktopCountOnWorker();
        if (count <= 1) return;

        int current = GetCurrentDesktopIndexOnWorker();
        if (current >= count - 1)
        {
            SwitchToDesktopIndexOnWorker(0, count);
        }
    }

    private void HandleSwitchLeftOnWorker()
    {
        int count = GetDesktopCountOnWorker();
        if (count <= 1) return;

        int current = GetCurrentDesktopIndexOnWorker();
        if (current <= 0)
        {
            SwitchToDesktopIndexOnWorker(count - 1, count);
        }
    }

    private int GetDesktopCountOnWorker()
    {
        EnsureComInitializedOnWorkerThread();
        if (_managerInternal != null)
        {
            try
            {
                return _managerInternal.GetCount();
            }
            catch { }
        }

        return GetDesktopCountFromRegistry();
    }

    private int GetCurrentDesktopIndexOnWorker()
    {
        EnsureComInitializedOnWorkerThread();
        if (_managerInternal != null)
        {
            try
            {
                var currentDesktop = _managerInternal.GetCurrentDesktop();
                if (currentDesktop != null)
                {
                    Guid currentId = currentDesktop.GetId();
                    _managerInternal.GetDesktops(out IObjectArray desktops);
                    try
                    {
                        desktops.GetCount(out int count);
                        var iid = typeof(IVirtualDesktop).GUID;

                        for (int i = 0; i < count; i++)
                        {
                            desktops.GetAt(i, ref iid, out object objDesktop);
                            if (objDesktop is IVirtualDesktop vd && vd.GetId() == currentId)
                            {
                                return i;
                            }
                        }
                    }
                    finally
                    {
                        if (Marshal.IsComObject(desktops))
                        {
                            try { Marshal.ReleaseComObject(desktops); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        return GetCurrentDesktopIndexFromRegistry();
    }

    private void SwitchToDesktopIndexOnWorker(int index, int desktopCount)
    {
        EnsureComInitializedOnWorkerThread();

        if (_managerInternal != null)
        {
            try
            {
                _managerInternal.GetDesktops(out IObjectArray desktops);
                object? objDesktop = null;
                try
                {
                    var iid = typeof(IVirtualDesktop).GUID;
                    desktops.GetAt(index, ref iid, out objDesktop);
                }
                finally
                {
                    if (Marshal.IsComObject(desktops))
                    {
                        try { Marshal.ReleaseComObject(desktops); } catch { }
                    }
                }

                if (objDesktop is IVirtualDesktop desktop)
                {
                    IntPtr hWnd = FindWindow("Shell_TrayWnd", "");
                    if (hWnd != IntPtr.Zero)
                    {
                        uint desktopThreadId = GetWindowThreadProcessId(hWnd, out _);
                        uint foregroundThreadId = GetWindowThreadProcessId(GetForegroundWindow(), out _);
                        uint currentThreadId = GetCurrentThreadId();

                        if (desktopThreadId != 0 && foregroundThreadId != 0 && foregroundThreadId != currentThreadId)
                        {
                            AttachThreadInput(desktopThreadId, currentThreadId, true);
                            AttachThreadInput(foregroundThreadId, currentThreadId, true);
                            SetForegroundWindow(hWnd);
                            AttachThreadInput(foregroundThreadId, currentThreadId, false);
                            AttachThreadInput(desktopThreadId, currentThreadId, false);
                        }
                    }

                    _managerInternal.WaitForAnimationToComplete();
                    _managerInternal.SwitchDesktopWithAnimation(desktop);
                    _managerInternal.WaitForAnimationToComplete();
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VirtualDesktopLoop] COM switch failed: {ex.Message}");
            }
        }

        FallbackKeySwitch(index, desktopCount);
    }

    public static int GetDesktopCount()
    {
        return GetDesktopCountFromRegistry();
    }

    public static int GetCurrentDesktopIndex()
    {
        return GetCurrentDesktopIndexFromRegistry();
    }

    private static void FallbackKeySwitch(int targetIndex, int count)
    {
        if (count <= 1) return;

        byte directionKey = (byte)(targetIndex == 0 ? VK_LEFT : VK_RIGHT);
        int steps = count - 1;

        keybd_event(VK_LWIN, 0, 0, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);

        for (int i = 0; i < steps; i++)
        {
            keybd_event(directionKey, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            keybd_event(directionKey, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(50);
        }

        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private static int GetDesktopCountFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops");
            if (key != null)
            {
                if (key.GetValue("VirtualDesktopIDs") is byte[] bytes && bytes.Length >= 16)
                {
                    return bytes.Length / 16;
                }

                using var subKey = key.OpenSubKey("Desktops");
                if (subKey != null)
                {
                    return subKey.SubKeyCount;
                }
            }
        }
        catch { }

        return 1;
    }

    private static int GetCurrentDesktopIndexFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops");
            if (key != null && key.GetValue("VirtualDesktopIDs") is byte[] allBytes && allBytes.Length >= 16)
            {
                byte[]? currentBytes = key.GetValue("CurrentVirtualDesktop") as byte[];
                if (currentBytes == null || currentBytes.Length < 16)
                {
                    int sessionId = Process.GetCurrentProcess().SessionId;
                    using var sessionKey = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\{sessionId}\VirtualDesktops");
                    currentBytes = sessionKey?.GetValue("CurrentVirtualDesktop") as byte[];
                }

                if (currentBytes != null && currentBytes.Length >= 16)
                {
                    var currentGuid = new Guid(currentBytes);
                    int count = allBytes.Length / 16;
                    for (int i = 0; i < count; i++)
                    {
                        var span = new byte[16];
                        Array.Copy(allBytes, i * 16, span, 0, 16);
                        if (new Guid(span) == currentGuid)
                        {
                            return i;
                        }
                    }
                }
            }
        }
        catch { }

        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        GC.SuppressFinalize(this);
    }
}
