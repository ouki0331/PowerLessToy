using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PowerLessToy.AccessHistory.App;

public class AccessTracker
{
    private const string GlobalTrackerMutexName = @"Global\PowerLessToy.AccessHistory.TrackerLock";
    private const string LocalTrackerMutexName = @"PowerLessToy.AccessHistory.TrackerLock";
    private const int PollingIntervalMs = 1000;
    private const int BootstrapMaxItems = 500;

    private readonly DatabaseManager _db;
    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private FileSystemWatcher? _recentWatcher;
    private Thread? _pollingThread;
    private Thread? _mutexOwnerThread;
    private ManualResetEventSlim? _mutexReleaseEvent;
    private bool _ownsCollectorLock;

    // 処理済みのウィンドウハンドルとパスを記録し、重複記録を避ける
    private readonly Dictionary<long, string> _lastWindowPaths = new();
    private long _lastHeartbeatTick;

    #region Native Win32 IShellLinkW Interop
    private const uint SLGP_RAWPATH = 0x00000004;
    private const int STGM_READ = 0;

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchMaxPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, [Out] StringBuilder pszPath);
    #endregion

    public AccessTracker(DatabaseManager db)
    {
        _db = db;
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_cts != null)
            {
                AccessHistoryLogger.LogWarn("AccessTracker.Start called, but tracker is already running.");
                return;
            }

            if (!TryAcquireCollectorMutex())
            {
                AccessHistoryLogger.LogInfo("Another process already holds the AccessHistory collector lock. Skipping background collector startup in this process.");
                return;
            }

            AccessHistoryLogger.LogInfo("Starting AccessTracker (Explorer polling, Recent bootstrap & Recent files watcher)...");
            _cts = new CancellationTokenSource();

            StartExplorerPolling(_cts.Token);
            StartRecentFilesWatcher();
            StartRecentBootstrap(_cts.Token);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? ctsToCancel;
        FileSystemWatcher? watcherToDispose;
        Thread? pollingThread;
        Thread? mutexThread;
        ManualResetEventSlim? releaseEvent;

        lock (_stateLock)
        {
            ctsToCancel = _cts;
            _cts = null;

            watcherToDispose = _recentWatcher;
            _recentWatcher = null;

            pollingThread = _pollingThread;
            _pollingThread = null;

            mutexThread = _mutexOwnerThread;
            _mutexOwnerThread = null;

            releaseEvent = _mutexReleaseEvent;
            _mutexReleaseEvent = null;
        }

        if (ctsToCancel != null)
        {
            AccessHistoryLogger.LogInfo("Stopping AccessTracker...");
            try
            {
                ctsToCancel.Cancel();
            }
            catch (Exception ex)
            {
                AccessHistoryLogger.LogWarn("Error cancelling AccessTracker CancellationTokenSource", ex);
            }
        }

        try
        {
            if (watcherToDispose != null)
            {
                watcherToDispose.EnableRaisingEvents = false;
                watcherToDispose.Dispose();
                AccessHistoryLogger.LogInfo("Recent files FileSystemWatcher disposed.");
            }
        }
        catch (Exception ex)
        {
            AccessHistoryLogger.LogError("Error while disposing Recent files watcher", ex);
        }

        if (pollingThread != null && pollingThread.IsAlive)
        {
            try
            {
                pollingThread.Join(1500);
            }
            catch { }
        }

        ctsToCancel?.Dispose();

        if (releaseEvent != null)
        {
            try
            {
                releaseEvent.Set();
                mutexThread?.Join(1500);
            }
            catch (Exception ex)
            {
                AccessHistoryLogger.LogWarn("Error waiting for tracker mutex release", ex);
            }
            finally
            {
                releaseEvent.Dispose();
                _ownsCollectorLock = false;
            }
        }

        AccessHistoryLogger.LogInfo("AccessTracker stopped.");
    }

    /// <summary>
    /// Acquires the single-collector named Mutex on a dedicated owner thread so
    /// WaitOne and ReleaseMutex are guaranteed to execute on the same OS thread.
    /// </summary>
    private bool TryAcquireCollectorMutex()
    {
        var acquiredReady = new ManualResetEventSlim(false);
        var releaseEvent = new ManualResetEventSlim(false);
        bool acquired = false;

        var ownerThread = new Thread(() =>
        {
            Mutex? mutex = null;
            bool hasHandle = false;
            try
            {
                try
                {
                    mutex = new Mutex(false, GlobalTrackerMutexName);
                }
                catch (UnauthorizedAccessException)
                {
                    AccessHistoryLogger.LogWarn($"Access denied creating '{GlobalTrackerMutexName}', falling back to '{LocalTrackerMutexName}'.");
                    mutex = new Mutex(false, LocalTrackerMutexName);
                }
                catch (Exception ex)
                {
                    AccessHistoryLogger.LogWarn($"Failed creating '{GlobalTrackerMutexName}': {ex.Message}. Falling back to '{LocalTrackerMutexName}'.");
                    mutex = new Mutex(false, LocalTrackerMutexName);
                }

                try
                {
                    hasHandle = mutex.WaitOne(0, false);
                }
                catch (AbandonedMutexException)
                {
                    AccessHistoryLogger.LogWarn("Acquired abandoned AccessHistory collector Mutex from a previously terminated process.");
                    hasHandle = true;
                }

                acquired = hasHandle;
                acquiredReady.Set();

                if (hasHandle)
                {
                    AccessHistoryLogger.LogInfo("Acquired AccessHistory single-collector Mutex lock.");
                    releaseEvent.Wait();
                }
            }
            catch (Exception ex)
            {
                AccessHistoryLogger.LogError("Exception in collector Mutex owner thread", ex);
                acquired = false;
                acquiredReady.Set();
            }
            finally
            {
                if (hasHandle && mutex != null)
                {
                    try
                    {
                        mutex.ReleaseMutex();
                        AccessHistoryLogger.LogInfo("Released AccessHistory single-collector Mutex lock.");
                    }
                    catch (Exception ex)
                    {
                        AccessHistoryLogger.LogWarn("Failed releasing collector Mutex", ex);
                    }
                }

                try
                {
                    mutex?.Dispose();
                }
                catch { }
            }
        });

        ownerThread.IsBackground = true;
        ownerThread.Name = "AccessHistory-CollectorMutexOwner";
        ownerThread.Start();

        acquiredReady.Wait(3000);
        acquiredReady.Dispose();

        if (acquired)
        {
            _mutexOwnerThread = ownerThread;
            _mutexReleaseEvent = releaseEvent;
            _ownsCollectorLock = true;
            return true;
        }

        releaseEvent.Set();
        releaseEvent.Dispose();
        return false;
    }

    public static string? NormalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string candidate = rawPath.Trim();

        // Decode file:// or file:/// URLs (Explorer LocationURL fallback)
        if (candidate.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            candidate = DecodeFileUrl(candidate) ?? string.Empty;
        }

        candidate = candidate.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        // Ignore shell namespace / virtual CLSID paths (e.g. ::{20D04FE0-...})
        if (candidate.StartsWith("::", StringComparison.Ordinal))
        {
            return null;
        }

        candidate = candidate.Replace('/', '\\');

        // Must contain a path separator to avoid non-filesystem shell names like "Home" or "Desktop"
        if (!candidate.Contains('\\'))
        {
            return null;
        }

        // Collapse duplicate backslashes after the leading UNC prefix if any
        if (candidate.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string rest = candidate.Substring(2);
            while (rest.Contains(@"\\", StringComparison.Ordinal))
            {
                rest = rest.Replace(@"\\", @"\", StringComparison.Ordinal);
            }
            candidate = @"\\" + rest;
        }
        else
        {
            while (candidate.Contains(@"\\", StringComparison.Ordinal))
            {
                candidate = candidate.Replace(@"\\", @"\", StringComparison.Ordinal);
            }
        }

        // Trim trailing backslashes except for drive roots like "C:\"
        if (candidate.Length == 3 && char.IsLetter(candidate[0]) && candidate[1] == ':' && candidate[2] == '\\')
        {
            return candidate;
        }

        candidate = candidate.TrimEnd('\\');
        if (candidate.Length == 2 && char.IsLetter(candidate[0]) && candidate[1] == ':')
        {
            return candidate + @"\";
        }

        if (string.IsNullOrWhiteSpace(candidate) || candidate == @"\\")
        {
            return null;
        }

        return candidate;
    }

    private static string? DecodeFileUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.IsFile)
            {
                string local = uri.LocalPath;
                if (!string.IsNullOrWhiteSpace(local))
                {
                    return local;
                }
            }
        }
        catch { }

        // Manual fallback for non-standard file:/// or file://wsl.localhost/... URLs
        string trimmed = url;
        if (trimmed.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(8);
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(trimmed);
            }
            return Uri.UnescapeDataString(trimmed);
        }

        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = @"\\" + trimmed.Substring(7);
            return Uri.UnescapeDataString(trimmed);
        }

        return null;
    }

    public SourceType DetermineSourceType(string path)
    {
        if (string.IsNullOrEmpty(path)) return SourceType.Local;

        string normalized = path.Replace('/', '\\');

        if (normalized.Equals(@"\\wsl$", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(@"\\wsl.localhost", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(@"\\wsl$\", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase))
        {
            return SourceType.WSL;
        }
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return SourceType.SMB;
        }
        if (normalized.Length >= 2 && normalized[1] == ':')
        {
            try
            {
                var drive = new DriveInfo(normalized.Substring(0, 2));
                if (drive.DriveType == DriveType.Network)
                {
                    return SourceType.SMB;
                }
            }
            catch (Exception ex)
            {
                AccessHistoryLogger.LogDebug($"DriveInfo check failed for path '{path}': {ex.Message}");
            }
        }
        return SourceType.Local;
    }

    private static string ExtractDisplayName(string normalizedPath)
    {
        string name = Path.GetFileName(normalizedPath.TrimEnd('\\'));
        return string.IsNullOrEmpty(name) ? normalizedPath : name;
    }

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try
            {
                Marshal.ReleaseComObject(comObj);
            }
            catch { }
        }
    }

    /// <summary>
    /// Resolves a Windows .lnk shortcut target using native IShellLinkW + IPersistFile
    /// on an STA thread (with GetIDList + SHGetPathFromIDListW fallback).
    /// </summary>
    private static string? ResolveShortcutTarget(string lnkPath)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return ResolveShortcutTargetOnCurrentStaThread(lnkPath);
        }

        string? resolved = null;
        var staThread = new Thread(() =>
        {
            resolved = ResolveShortcutTargetOnCurrentStaThread(lnkPath);
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        staThread.Join(3000);
        return resolved;
    }

    private static string? ResolveShortcutTargetOnCurrentStaThread(string lnkPath)
    {
        object? linkObj = null;
        try
        {
            linkObj = new ShellLink();
            var persistFile = (IPersistFile)linkObj;
            persistFile.Load(lnkPath, STGM_READ);

            var shellLink = (IShellLinkW)linkObj;
            var pathBuilder = new StringBuilder(1024);

            shellLink.GetPath(pathBuilder, pathBuilder.Capacity, IntPtr.Zero, 0);
            string target = pathBuilder.ToString();

            if (string.IsNullOrWhiteSpace(target))
            {
                pathBuilder.Clear();
                shellLink.GetPath(pathBuilder, pathBuilder.Capacity, IntPtr.Zero, SLGP_RAWPATH);
                target = pathBuilder.ToString();
            }

            if (string.IsNullOrWhiteSpace(target))
            {
                IntPtr pidl = IntPtr.Zero;
                try
                {
                    shellLink.GetIDList(out pidl);
                    if (pidl != IntPtr.Zero)
                    {
                        var pidlPath = new StringBuilder(1024);
                        if (SHGetPathFromIDListW(pidl, pidlPath))
                        {
                            target = pidlPath.ToString();
                        }
                    }
                }
                finally
                {
                    if (pidl != IntPtr.Zero)
                    {
                        Marshal.FreeCoTaskMem(pidl);
                    }
                }
            }

            return NormalizePath(target);
        }
        catch (Exception ex)
        {
            AccessHistoryLogger.LogDebug($"IShellLinkW resolution failed for '{lnkPath}': {ex.Message}");
            return null;
        }
        finally
        {
            ReleaseComObjectSafe(linkObj);
        }
    }

    private void StartRecentBootstrap(CancellationToken token)
    {
        var thread = new Thread(() =>
        {
            try
            {
                string recentPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Windows\Recent");

                if (!Directory.Exists(recentPath))
                {
                    AccessHistoryLogger.LogWarn($"Recent directory does not exist for bootstrap: '{recentPath}'");
                    return;
                }

                AccessHistoryLogger.LogInfo($"Starting Recent folder bootstrap import (up to {BootstrapMaxItems} items) from '{recentPath}'...");

                var lnkFiles = new DirectoryInfo(recentPath)
                    .EnumerateFiles("*.lnk", new EnumerationOptions
                    {
                        RecurseSubdirectories = false,
                        IgnoreInaccessible = true
                    })
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(BootstrapMaxItems)
                    .ToList();

                int imported = 0;
                int skipped = 0;

                foreach (var lnkFile in lnkFiles)
                {
                    if (token.IsCancellationRequested) break;

                    try
                    {
                        string? targetPath = ResolveShortcutTargetOnCurrentStaThread(lnkFile.FullName);
                        if (string.IsNullOrEmpty(targetPath))
                        {
                            skipped++;
                            continue;
                        }

                        SourceType srcType = DetermineSourceType(targetPath);

                        // For Local paths verify existence; allow SMB/WSL paths as recorded by Windows Recent
                        // so offline/suspended shares or distros are preserved without network timeout delays.
                        if (srcType == SourceType.Local && !File.Exists(targetPath) && !Directory.Exists(targetPath))
                        {
                            skipped++;
                            continue;
                        }

                        string fileName = ExtractDisplayName(targetPath);
                        if (_db.RecordAccessIfNotExists(targetPath, fileName, srcType, lnkFile.LastWriteTimeUtc))
                        {
                            imported++;
                        }
                    }
                    catch (Exception itemEx)
                    {
                        AccessHistoryLogger.LogDebug($"Bootstrap skipped '{lnkFile.FullName}': {itemEx.Message}");
                        skipped++;
                    }
                }

                AccessHistoryLogger.LogInfo($"Recent folder bootstrap completed: Scanned={lnkFiles.Count}, ImportedNew={imported}, Skipped={skipped}.");
            }
            catch (Exception ex)
            {
                AccessHistoryLogger.LogError("Unexpected error during Recent folder bootstrap", ex);
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Name = "AccessHistory-RecentBootstrap";
        thread.Start();
    }

    private void StartExplorerPolling(CancellationToken token)
    {
        var thread = new Thread(() =>
        {
            AccessHistoryLogger.LogInfo($"Explorer polling thread started. TID={Environment.CurrentManagedThreadId}, ApartmentState={Thread.CurrentThread.GetApartmentState()}, IntervalMs={PollingIntervalMs}");
            _lastHeartbeatTick = Environment.TickCount64;

            Type? shellAppType = Type.GetTypeFromProgID("Shell.Application");
            if (shellAppType == null)
            {
                AccessHistoryLogger.LogError("Type.GetTypeFromProgID('Shell.Application') returned null. Shell COM is unavailable.");
            }

            while (!token.IsCancellationRequested)
            {
                object? shellObj = null;
                object? windowsObj = null;

                try
                {
                    if (shellAppType != null)
                    {
                        try
                        {
                            shellObj = Activator.CreateInstance(shellAppType);
                        }
                        catch (Exception ex)
                        {
                            AccessHistoryLogger.LogError("Failed to create 'Shell.Application' COM instance via Activator.CreateInstance", ex);
                        }

                        if (shellObj != null)
                        {
                            dynamic shell = shellObj;
                            try
                            {
                                windowsObj = shell.Windows();
                            }
                            catch (Exception ex)
                            {
                                AccessHistoryLogger.LogError("Failed to call shell.Windows() on Shell.Application", ex);
                            }

                            if (windowsObj != null)
                            {
                                dynamic windows = windowsObj;
                                int count = 0;
                                try
                                {
                                    count = windows.Count;
                                }
                                catch (Exception ex)
                                {
                                    AccessHistoryLogger.LogError("Failed to read windows.Count from Shell.Windows()", ex);
                                }

                                var currentWindowHwnds = new HashSet<long>();

                                for (int i = 0; i < count; i++)
                                {
                                    if (token.IsCancellationRequested) break;

                                    object? windowObj = null;
                                    object? documentObj = null;
                                    object? folderObj = null;
                                    object? selfObj = null;

                                    try
                                    {
                                        try
                                        {
                                            windowObj = windows.Item(i);
                                        }
                                        catch (Exception ex)
                                        {
                                            AccessHistoryLogger.LogDebug($"Failed to get window item at index {i}: {ex.Message}");
                                            continue;
                                        }

                                        if (windowObj == null) continue;
                                        dynamic window = windowObj;

                                        long hwnd = 0;
                                        try { hwnd = Convert.ToInt64(window.HWND); } catch { hwnd = i; }
                                        currentWindowHwnds.Add(hwnd);

                                        string name = string.Empty;
                                        try { name = Convert.ToString(window.Name) ?? string.Empty; } catch { }

                                        // ファイルエクスプローラーのみ処理 (Internet Explorer 等は除外)
                                        if (name.Contains("Internet Explorer", StringComparison.OrdinalIgnoreCase)) continue;

                                        string? rawPath = null;

                                        try
                                        {
                                            documentObj = window.Document;
                                            if (documentObj != null)
                                            {
                                                dynamic document = documentObj;
                                                folderObj = document.Folder;
                                                if (folderObj != null)
                                                {
                                                    dynamic folder = folderObj;
                                                    selfObj = folder.Self;
                                                    if (selfObj != null)
                                                    {
                                                        dynamic self = selfObj;
                                                        rawPath = Convert.ToString(self.Path);
                                                    }
                                                }
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            AccessHistoryLogger.LogDebug($"Could not read Folder.Self.Path for Explorer window HWND={hwnd} ('{name}'): {ex.Message}");
                                        }

                                        string? normalizedPath = NormalizePath(rawPath);

                                        // Fallback to window.LocationURL (handles file:///, file://wsl.localhost/..., SMB shares)
                                        if (string.IsNullOrEmpty(normalizedPath))
                                        {
                                            try
                                            {
                                                string? locationUrl = Convert.ToString(window.LocationURL);
                                                normalizedPath = NormalizePath(locationUrl);
                                            }
                                            catch (Exception locEx)
                                            {
                                                AccessHistoryLogger.LogDebug($"Could not read LocationURL for HWND={hwnd}: {locEx.Message}");
                                            }
                                        }

                                        if (!string.IsNullOrEmpty(normalizedPath))
                                        {
                                            if (!_lastWindowPaths.TryGetValue(hwnd, out string? lastPath) ||
                                                !string.Equals(lastPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                                            {
                                                _lastWindowPaths[hwnd] = normalizedPath;
                                                string folderName = ExtractDisplayName(normalizedPath);

                                                SourceType srcType = DetermineSourceType(normalizedPath);
                                                AccessHistoryLogger.LogInfo($"[Explorer Navigation Detected] HWND={hwnd}, Name='{name}', Path='{normalizedPath}', FolderName='{folderName}', Classified={srcType}");

                                                bool success = _db.RecordAccess(normalizedPath, folderName, srcType);
                                                if (!success)
                                                {
                                                    AccessHistoryLogger.LogWarn($"RecordAccess returned false for HWND={hwnd}, Path='{normalizedPath}'");
                                                }
                                            }
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        AccessHistoryLogger.LogWarn($"Unexpected error processing window item index {i}", ex);
                                    }
                                    finally
                                    {
                                        ReleaseComObjectSafe(selfObj);
                                        ReleaseComObjectSafe(folderObj);
                                        ReleaseComObjectSafe(documentObj);
                                        ReleaseComObjectSafe(windowObj);
                                    }
                                }

                                // 閉じたウィンドウのクリーンアップ
                                var keysToRemove = new List<long>();
                                foreach (var key in _lastWindowPaths.Keys)
                                {
                                    if (!currentWindowHwnds.Contains(key))
                                    {
                                        keysToRemove.Add(key);
                                    }
                                }
                                foreach (var key in keysToRemove)
                                {
                                    string closedPath = _lastWindowPaths[key];
                                    _lastWindowPaths.Remove(key);
                                    AccessHistoryLogger.LogDebug($"Explorer window HWND={key} closed (was '{closedPath}'). Untracked.");
                                }

                                // 定期ハートビートサマリー (30秒毎)
                                long nowTick = Environment.TickCount64;
                                if (nowTick - _lastHeartbeatTick >= 30000)
                                {
                                    _lastHeartbeatTick = nowTick;
                                    AccessHistoryLogger.LogInfo($"[ExplorerPollSummary] Polling healthy (ownsLock={_ownsCollectorLock}). Active Explorer windows: {count}, Tracked unique windows: {_lastWindowPaths.Count}.");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    AccessHistoryLogger.LogError("Unexpected top-level exception in Explorer polling loop", ex);
                }
                finally
                {
                    ReleaseComObjectSafe(windowsObj);
                    ReleaseComObjectSafe(shellObj);
                }

                if (token.WaitHandle.WaitOne(PollingIntervalMs))
                {
                    break;
                }
            }

            AccessHistoryLogger.LogInfo("Explorer polling thread loop terminated.");
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Name = "AccessHistory-ExplorerPoller";
        _pollingThread = thread;
        thread.Start();
    }

    private void StartRecentFilesWatcher()
    {
        string recentPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Recent");
        AccessHistoryLogger.LogInfo($"Initializing Recent files FileSystemWatcher on '{recentPath}'...");

        if (!Directory.Exists(recentPath))
        {
            AccessHistoryLogger.LogWarn($"Recent directory does not exist: '{recentPath}'. FileSystemWatcher will not start.");
            return;
        }

        try
        {
            _recentWatcher = new FileSystemWatcher(recentPath, "*.lnk")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                IncludeSubdirectories = true
            };

            _recentWatcher.Created += OnRecentFileChanged;
            _recentWatcher.Changed += OnRecentFileChanged;
            _recentWatcher.Error += (s, e) =>
            {
                AccessHistoryLogger.LogError("FileSystemWatcher on Recent folder encountered an internal buffer error", e.GetException());
            };

            _recentWatcher.EnableRaisingEvents = true;
            AccessHistoryLogger.LogInfo($"Recent files FileSystemWatcher successfully started on '{recentPath}'.");
        }
        catch (Exception ex)
        {
            AccessHistoryLogger.LogError($"Failed to start FileSystemWatcher on Recent folder: '{recentPath}'", ex);
        }
    }

    private void OnRecentFileChanged(object sender, FileSystemEventArgs e)
    {
        AccessHistoryLogger.LogDebug($"[Recent .lnk Event] ChangeType={e.ChangeType}, Path='{e.FullPath}'");

        // Windows の .lnk 書き込み完了を待つため少しディレイを置く
        Task.Run(async () =>
        {
            await Task.Delay(500);
            try
            {
                if (!File.Exists(e.FullPath))
                {
                    AccessHistoryLogger.LogDebug($"Recent .lnk file disappeared or inaccessible before parsing: '{e.FullPath}'");
                    return;
                }

                string? targetPath = ResolveShortcutTarget(e.FullPath);
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    AccessHistoryLogger.LogDebug($"Shortcut '{e.FullPath}' has empty or non-filesystem TargetPath.");
                    return;
                }

                SourceType srcType = DetermineSourceType(targetPath);
                bool exists = srcType != SourceType.Local || File.Exists(targetPath) || Directory.Exists(targetPath);

                if (exists)
                {
                    string fileName = ExtractDisplayName(targetPath);
                    AccessHistoryLogger.LogInfo($"[Recent Shortcut Resolved] Lnk='{e.FullPath}', TargetPath='{targetPath}', FileName='{fileName}', Classified={srcType}");

                    bool success = _db.RecordAccess(targetPath, fileName, srcType);
                    if (!success)
                    {
                        AccessHistoryLogger.LogWarn($"RecordAccess returned false for recent target '{targetPath}'");
                    }
                }
                else
                {
                    AccessHistoryLogger.LogWarn($"Recent shortcut target does not exist on disk: '{targetPath}' (from '{e.FullPath}')");
                }
            }
            catch (Exception ex)
            {
                AccessHistoryLogger.LogError($"Unexpected exception handling Recent shortcut '{e.FullPath}'", ex);
            }
        });
    }
}
