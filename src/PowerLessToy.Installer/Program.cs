using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace PowerLessToy.Installer;

internal static class Program
{
    private const string TargetFramework = "net10.0-windows10.0.26100.0";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    #region Native Win32 ShellLink for optional Desktop shortcut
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
    #endregion

    private sealed class InstallerOptions
    {
        public string Architecture { get; set; } =
            RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "ARM64" : "x64";
        public bool CreateDesktopShortcut { get; set; }
        public bool ShortcutExplicitlySpecified { get; set; }
        public bool RestartPowerToys { get; set; } = true;
        public bool Silent { get; set; }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var options = ParseArgs(args);
        string rid = options.Architecture.Equals("ARM64", StringComparison.OrdinalIgnoreCase)
            ? "win-arm64"
            : "win-x64";

        PrintBanner(options.Architecture, rid);

        try
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? repoRoot = FindRepoRoot(baseDir);

            bool hasPrebuilt =
                Directory.Exists(Path.Combine(baseDir, "AccessHistory")) ||
                Directory.Exists(Path.Combine(baseDir, "NotifyPosition")) ||
                Directory.Exists(Path.Combine(baseDir, "Everything"));

            // 1. Resolve PowerToys Run plugin directories (per-user %LOCALAPPDATA%, no admin required)
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string modernPluginsDir = Path.Combine(localAppData, "Microsoft", "PowerToys", "PowerToys Run", "Plugins");
            string legacyPluginsDir = Path.Combine(localAppData, "PowerToys", "RunPlugins");

            string primaryPluginsDir = modernPluginsDir;
            if (!Directory.Exists(primaryPluginsDir))
            {
                if (Directory.Exists(legacyPluginsDir))
                {
                    primaryPluginsDir = legacyPluginsDir;
                }
                else
                {
                    Directory.CreateDirectory(primaryPluginsDir);
                }
            }

            string targetAccess = Path.Combine(primaryPluginsDir, "AccessHistory");
            string targetNotify = Path.Combine(primaryPluginsDir, "NotifyPosition");
            string targetEverything = Path.Combine(primaryPluginsDir, "Everything");

            // 2. Stop running PowerToys / PowerLessToy processes (excluding self)
            WriteStep("[1/4] 実行中の PowerToys / PowerLessToy プロセスを停止しています...");
            StopRunningProcesses();

            // 3. Deploy from prebuilt folders or build from src/
            if (hasPrebuilt)
            {
                WriteStep("[2/4] 同梱のビルド済みパッケージを配置しています...");
                DeployPrebuiltFolder(Path.Combine(baseDir, "AccessHistory"), targetAccess, "AccessHistory", rid);
                DeployPrebuiltFolder(Path.Combine(baseDir, "NotifyPosition"), targetNotify, "NotifyPosition", rid);
                DeployPrebuiltFolder(Path.Combine(baseDir, "Everything"), targetEverything, "Everything", rid);
            }
            else if (repoRoot != null)
            {
                string srcDir = Path.Combine(repoRoot, "src");
                WriteStep($"[2/4] ソースコードからビルド & 配置しています ({srcDir})...");
                BuildAndDeployFromSource(srcDir, options.Architecture, rid, targetAccess, targetNotify, targetEverything);
            }
            else
            {
                WriteError("ビルド済みフォルダ (AccessHistory / NotifyPosition / Everything) もソースコード (src/) も見つかりませんでした。");
                WaitIfInteractive(options);
                return 1;
            }

            // Sync Legacy plugins folder if it already exists and differs from primary
            if (Directory.Exists(legacyPluginsDir) &&
                !string.Equals(primaryPluginsDir, legacyPluginsDir, StringComparison.OrdinalIgnoreCase))
            {
                WriteInfo("Legacy プラグインフォルダにも同期しています...");
                CopyDirectoryClean(targetAccess, Path.Combine(legacyPluginsDir, "AccessHistory"));
                CopyDirectoryClean(targetNotify, Path.Combine(legacyPluginsDir, "NotifyPosition"));
                CopyDirectoryClean(targetEverything, Path.Combine(legacyPluginsDir, "Everything"));
            }

            // 4. Optional Desktop shortcut
            WriteStep("[3/4] オプション設定 (デスクトップショートカット)...");
            bool shouldCreateShortcut = options.CreateDesktopShortcut;
            if (!options.ShortcutExplicitlySpecified && !options.Silent && !Console.IsInputRedirected)
            {
                Console.Write("デスクトップに AccessHistory ショートカットを作成しますか? [y/N]: ");
                string? answer = Console.ReadLine()?.Trim();
                shouldCreateShortcut = string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
            }

            if (shouldCreateShortcut)
            {
                TryCreateDesktopShortcut(targetAccess);
            }
            else
            {
                WriteInfo("デスクトップショートカットの作成をスキップしました。");
            }

            // 5. Restart PowerToys
            WriteStep("[4/4] PowerToys を確認・再起動しています...");
            string? ptExe = FindPowerToysExecutable();
            if (options.RestartPowerToys)
            {
                if (ptExe != null)
                {
                    WriteInfo($"PowerToys を起動しています: {ptExe}");
                    Process.Start(new ProcessStartInfo(ptExe) { UseShellExecute = true });
                }
                else
                {
                    WriteWarn("PowerToys.exe が見つかりませんでした。手動で PowerToys を起動してください。");
                }
            }

            // 6. Diagnostics Report
            PrintDiagnostics(options.Architecture, rid, primaryPluginsDir, targetAccess, targetNotify, targetEverything, ptExe);
            WaitIfInteractive(options);
            return 0;
        }
        catch (Exception ex)
        {
            WriteError($"インストール中にエラーが発生しました: {ex.Message}");
            Console.WriteLine(ex);
            WaitIfInteractive(options);
            return 1;
        }
    }

    private static InstallerOptions ParseArgs(string[] args)
    {
        var opts = new InstallerOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if ((arg.Equals("--arch", StringComparison.OrdinalIgnoreCase) || arg.Equals("-a", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
            {
                string val = args[++i];
                opts.Architecture = val.Equals("ARM64", StringComparison.OrdinalIgnoreCase) ? "ARM64" : "x64";
            }
            else if (arg.Equals("--desktop-shortcut", StringComparison.OrdinalIgnoreCase) || arg.Equals("--shortcut", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateDesktopShortcut = true;
                opts.ShortcutExplicitlySpecified = true;
            }
            else if (arg.Equals("--no-shortcut", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateDesktopShortcut = false;
                opts.ShortcutExplicitlySpecified = true;
            }
            else if (arg.Equals("--no-restart", StringComparison.OrdinalIgnoreCase))
            {
                opts.RestartPowerToys = false;
            }
            else if (arg.Equals("--silent", StringComparison.OrdinalIgnoreCase) || arg.Equals("-y", StringComparison.OrdinalIgnoreCase))
            {
                opts.Silent = true;
            }
        }
        return opts;
    }

    private static string? FindRepoRoot(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string sln = Path.Combine(dir.FullName, "src", "NotifyPositionChanger.sln");
            if (File.Exists(sln))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static void StopRunningProcesses()
    {
        int currentPid = Environment.ProcessId;
        var stoppedAny = false;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == currentPid) continue;
                string name = proc.ProcessName;
                if (name.StartsWith("PowerToys", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("PowerLessToy", StringComparison.OrdinalIgnoreCase))
                {
                    WriteInfo($"  停止中: {name} (PID {proc.Id})");
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                    stoppedAny = true;
                }
            }
            catch
            {
                // Best effort for processes that already exited or are inaccessible
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (stoppedAny)
        {
            Thread.Sleep(1000);
        }
    }

    private static void DeployPrebuiltFolder(string sourceDir, string targetDir, string label, string rid)
    {
        if (!Directory.Exists(sourceDir))
        {
            WriteWarn($"  スキップ: {label} のパッケージフォルダが見つかりません ({sourceDir})");
            return;
        }

        CopyDirectoryClean(sourceDir, targetDir);
        EnsureSqliteNativeAtRoot(targetDir, rid);
        WriteSuccess($"  -> {label} を配置しました: {targetDir}");
    }

    private static void BuildAndDeployFromSource(
        string srcDir,
        string arch,
        string rid,
        string targetAccess,
        string targetNotify,
        string targetEverything)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"PowerLessToy_Build_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string tempAccess = Path.Combine(tempRoot, "AccessHistory");
            string tempNotify = Path.Combine(tempRoot, "NotifyPosition");
            string tempEverything = Path.Combine(tempRoot, "Everything");

            // 1. AccessHistory.App + Plugin
            string accessAppDir = Path.Combine(srcDir, "PowerLessToy.AccessHistory.App");
            string accessPluginDir = Path.Combine(srcDir, "Community.PowerToys.Run.Plugin.AccessHistory");
            RunDotnet($"publish \"{accessAppDir}\" -c Release -p:Platform={arch} -r {rid} --no-self-contained -o \"{tempAccess}\"");
            RunDotnet($"build \"{accessPluginDir}\" -c Release -p:Platform={arch}");
            string accessPluginBin = Path.Combine(accessPluginDir, "bin", arch, "Release", TargetFramework);
            CopyDirectoryMerge(accessPluginBin, tempAccess);
            EnsureSqliteNativeAtRoot(tempAccess, rid);
            CopyDirectoryClean(tempAccess, targetAccess);
            WriteSuccess($"  -> AccessHistory をビルド・配置しました: {targetAccess}");

            // 2. NotificationHost + Plugin
            string notifyHostDir = Path.Combine(srcDir, "PowerLessToy.NotificationHost");
            string notifyPluginDir = Path.Combine(srcDir, "Community.PowerToys.Run.Plugin.NotifyPosition");
            RunDotnet($"publish \"{notifyHostDir}\" -c Release -p:Platform={arch} -r {rid} --no-self-contained -o \"{tempNotify}\"");
            RunDotnet($"build \"{notifyPluginDir}\" -c Release -p:Platform={arch}");
            string notifyPluginBin = Path.Combine(notifyPluginDir, "bin", arch, "Release", TargetFramework);
            CopyDirectoryMerge(notifyPluginBin, tempNotify);
            CopyDirectoryClean(tempNotify, targetNotify);
            WriteSuccess($"  -> NotifyPosition をビルド・配置しました: {targetNotify}");

            // 3. Everything Plugin
            string everythingPluginDir = Path.Combine(srcDir, "Community.PowerToys.Run.Plugin.Everything");
            RunDotnet($"build \"{everythingPluginDir}\" -c Release -p:Platform={arch}");
            string everythingPluginBin = Path.Combine(everythingPluginDir, "bin", arch, "Release", TargetFramework);
            CopyDirectoryMerge(everythingPluginBin, tempEverything);
            CopyDirectoryClean(tempEverything, targetEverything);
            WriteSuccess($"  -> Everything をビルド・配置しました: {targetEverything}");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void RunDotnet(string arguments)
    {
        WriteInfo($"  dotnet {arguments}");
        var psi = new ProcessStartInfo("dotnet", arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("dotnet プロセスを起動できませんでした。");
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"dotnet コマンドが終了コード {proc.ExitCode} で失敗しました: dotnet {arguments}");
        }
    }

    private static void CopyDirectoryClean(string sourceDir, string targetDir)
    {
        if (Directory.Exists(targetDir))
        {
            Directory.Delete(targetDir, recursive: true);
        }
        CopyDirectoryMerge(sourceDir, targetDir);
    }

    private static void CopyDirectoryMerge(string sourceDir, string targetDir)
    {
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"ソースディレクトリが見つかりません: {sourceDir}");
        }

        Directory.CreateDirectory(targetDir);

        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string destFile = Path.Combine(targetDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            string destSubDir = Path.Combine(targetDir, Path.GetFileName(subDir));
            CopyDirectoryMerge(subDir, destSubDir);
        }
    }

    private static void EnsureSqliteNativeAtRoot(string accessDir, string rid)
    {
        string nativeCandidate = Path.Combine(accessDir, "runtimes", rid, "native", "e_sqlite3.dll");
        if (File.Exists(nativeCandidate))
        {
            File.Copy(nativeCandidate, Path.Combine(accessDir, "e_sqlite3.dll"), overwrite: true);
        }
    }

    private static void TryCreateDesktopShortcut(string targetAccess)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string lnkPath = Path.Combine(desktop, "AccessHistory.lnk");
            string exePath = Path.Combine(targetAccess, "PowerLessToy.AccessHistory.App.exe");
            string iconPath = Path.Combine(targetAccess, "Images", "history.dark.png");

            object linkObj = new ShellLink();
            try
            {
                var shellLink = (IShellLinkW)linkObj;
                shellLink.SetPath(exePath);
                shellLink.SetWorkingDirectory(targetAccess);
                shellLink.SetDescription("PowerLessToy Access History");
                if (File.Exists(iconPath))
                {
                    shellLink.SetIconLocation(iconPath, 0);
                }

                var persistFile = (IPersistFile)linkObj;
                persistFile.Save(lnkPath, true);
                WriteSuccess($"  デスクトップショートカットを作成しました: {lnkPath}");
            }
            finally
            {
                if (Marshal.IsComObject(linkObj))
                {
                    Marshal.ReleaseComObject(linkObj);
                }
            }
        }
        catch (Exception ex)
        {
            WriteWarn($"  ショートカット作成をスキップしました: {ex.Message}");
        }
    }

    private static string? FindPowerToysExecutable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        string[] candidates =
        {
            Path.Combine(localAppData, "PowerToys", "PowerToys.exe"),
            Path.Combine(localAppData, "Programs", "PowerToys", "PowerToys.exe"),
            Path.Combine(programFiles, "PowerToys", "PowerToys.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static void PrintDiagnostics(
        string arch,
        string rid,
        string primaryPluginsDir,
        string targetAccess,
        string targetNotify,
        string targetEverything,
        string? ptExe)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string notifyLogDir = Path.Combine(localAppData, "PowerLessToy", "NotifyPosition", "Logs");
        string accessLogDir = Path.Combine(localAppData, "PowerLessToy", "AccessHistory", "Logs");

        Console.WriteLine();
        WriteHeader("==========================================================");
        WriteHeader(" [診断情報] PowerLessToy インストール結果");
        WriteHeader("==========================================================");
        Console.WriteLine($"・プラグイン配置ルート: {primaryPluginsDir}");
        Console.WriteLine($"・ターゲットアーキ:     {arch} ({rid})");

        if (ptExe != null)
        {
            var vi = FileVersionInfo.GetVersionInfo(ptExe);
            Console.WriteLine($"・PowerToys:            {ptExe} (v{vi.ProductVersion ?? vi.FileVersion})");
        }
        else
        {
            Console.WriteLine("・PowerToys:            未検出");
        }

        bool everything14 = FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null) != IntPtr.Zero;
        bool everything15 = FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)", null) != IntPtr.Zero;
        string everythingStatus = everything14
            ? "稼働中 (Everything IPC)"
            : (everything15 ? "稼働中 (Everything 1.5a IPC)" : "未起動 (Everything を起動すると検索可能)");
        Console.WriteLine($"・Everything 状態:      {everythingStatus}");

        Console.WriteLine("・配置ファイル & SHA256 ハッシュ:");
        var checks = new (string Label, string FilePath)[]
        {
            ("NotificationHost.exe", Path.Combine(targetNotify, "PowerLessToy.NotificationHost.exe")),
            ("NotifyPosition Plugin", Path.Combine(targetNotify, "Community.PowerToys.Run.Plugin.NotifyPosition.dll")),
            ("AccessHistory.App.exe", Path.Combine(targetAccess, "PowerLessToy.AccessHistory.App.exe")),
            ("AccessHistory Plugin", Path.Combine(targetAccess, "Community.PowerToys.Run.Plugin.AccessHistory.dll")),
            ("e_sqlite3.dll", Path.Combine(targetAccess, "e_sqlite3.dll")),
            ("Everything Plugin", Path.Combine(targetEverything, "Community.PowerToys.Run.Plugin.Everything.dll"))
        };

        foreach (var (label, path) in checks)
        {
            if (File.Exists(path))
            {
                string hash = ComputeSha256Prefix(path);
                WriteSuccess($"    {label,-24}: [OK] (SHA256: {hash}...)");
            }
            else
            {
                WriteError($"    {label,-24}: [NG] 見つかりません ({path})");
            }
        }

        Console.WriteLine();
        Console.WriteLine("・ログ保存先フォルダ:");
        Console.WriteLine($"    NotifyPosition: {notifyLogDir}");
        Console.WriteLine($"    AccessHistory:  {accessLogDir}");
        Console.WriteLine();
        WriteSuccess("インストールが正常に完了しました！");
    }

    private static string ComputeSha256Prefix(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash)[..16];
    }

    private static void WaitIfInteractive(InstallerOptions options)
    {
        if (!options.Silent && !Console.IsInputRedirected)
        {
            Console.WriteLine();
            Console.Write("終了するには Enter キーを押してください...");
            Console.ReadLine();
        }
    }

    private static void PrintBanner(string arch, string rid)
    {
        WriteHeader("==========================================================");
        WriteHeader(" PowerLessToy Native Installer (.NET 10.0)");
        WriteHeader($" ターゲット: {arch} ({rid}) | インストール先: %LOCALAPPDATA%");
        WriteHeader("==========================================================");
    }

    private static void WriteHeader(string msg) => WriteColored(msg, ConsoleColor.Cyan);
    private static void WriteStep(string msg) => WriteColored("\n" + msg, ConsoleColor.Cyan);
    private static void WriteSuccess(string msg) => WriteColored(msg, ConsoleColor.Green);
    private static void WriteWarn(string msg) => WriteColored(msg, ConsoleColor.Yellow);
    private static void WriteError(string msg) => WriteColored(msg, ConsoleColor.Red);
    private static void WriteInfo(string msg) => Console.WriteLine(msg);

    private static void WriteColored(string msg, ConsoleColor color)
    {
        var prev = Console.ForegroundColor;
        try
        {
            Console.ForegroundColor = color;
            Console.WriteLine(msg);
        }
        finally
        {
            Console.ForegroundColor = prev;
        }
    }
}
