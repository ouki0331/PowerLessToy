using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using ManagedCommon;
using Wox.Plugin;

namespace Community.PowerToys.Run.Plugin.Everything;

public class Main : IPlugin, IContextMenu, IDisposable
{
    public static string PluginID => "E7A94F2B1C3D4E889012ABCD5678EF01";

    public string Name => "Everything Search";
    public string Description => "voidtools Everything IPC を使ってローカルファイルを高速検索します。";

    private PluginInitContext? _context;
    private EverythingIpcClient? _ipcClient;
    private string _iconPath = "Images\\everything.dark.png";
    private long _latestQuerySeq;
    private bool _disposed;

    public void Init(PluginInitContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _context.API.ThemeChanged += OnThemeChanged;
        UpdateIconPath(_context.API.GetCurrentTheme());

        _ipcClient = new EverythingIpcClient();
    }

    public List<Result> Query(Query query)
    {
        var results = new List<Result>();
        if (_disposed || _ipcClient == null || query == null)
        {
            return results;
        }

        bool isExplicitKeyword = string.Equals(query.ActionKeyword, "ev", StringComparison.OrdinalIgnoreCase);
        string search = (query.Search ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(search))
        {
            if (!isExplicitKeyword)
            {
                return results;
            }

            if (!_ipcClient.IsEverythingRunning())
            {
                results.Add(CreateEverythingNotRunningResult());
            }
            else
            {
                results.Add(new Result
                {
                    Title = "Everything で検索...",
                    SubTitle = "検索キーワードを入力してください (例: ev report.xlsx)",
                    IcoPath = _iconPath
                });
            }
            return results;
        }

        // Avoid spamming global queries on single characters
        if (!isExplicitKeyword && search.Length < 2)
        {
            return results;
        }

        // Short debounce to coalesce rapid keystrokes
        long seq = Interlocked.Increment(ref _latestQuerySeq);
        Thread.Sleep(35);
        if (Interlocked.Read(ref _latestQuerySeq) != seq)
        {
            return results;
        }

        if (!_ipcClient.IsEverythingRunning())
        {
            if (isExplicitKeyword)
            {
                results.Add(CreateEverythingNotRunningResult());
            }
            return results;
        }

        var response = _ipcClient.Query(search, maxResults: 25, timeoutMs: 1200);
        if (!response.IsAvailable)
        {
            if (isExplicitKeyword)
            {
                results.Add(CreateEverythingNotRunningResult());
            }
            return results;
        }

        int baseScore = isExplicitKeyword ? 100 : 40;
        for (int i = 0; i < response.Items.Count; i++)
        {
            EverythingItem item = response.Items[i];
            results.Add(new Result
            {
                Title = item.Name,
                SubTitle = item.FullPath,
                IcoPath = _iconPath,
                Score = Math.Max(1, baseScore - i),
                ContextData = item,
                Action = _ => OpenPath(item.FullPath)
            });
        }

        return results;
    }

    public List<ContextMenuResult> LoadContextMenus(Result selectedResult)
    {
        var menus = new List<ContextMenuResult>();
        if (selectedResult?.ContextData is not EverythingItem item)
        {
            return menus;
        }

        menus.Add(new ContextMenuResult
        {
            PluginName = Name,
            Title = "フォルダを開く / Open Containing Folder (Ctrl+Shift+Enter)",
            Glyph = "\xE838",
            FontFamily = "Segoe MDL2 Assets",
            AcceleratorKey = Key.Enter,
            AcceleratorModifiers = ModifierKeys.Control | ModifierKeys.Shift,
            Action = _ => OpenContainingFolder(item.FullPath)
        });

        menus.Add(new ContextMenuResult
        {
            PluginName = Name,
            Title = "パスをコピー / Copy Path (Ctrl+C)",
            Glyph = "\xE8C8",
            FontFamily = "Segoe MDL2 Assets",
            AcceleratorKey = Key.C,
            AcceleratorModifiers = ModifierKeys.Control,
            Action = _ => CopyPathToClipboard(item.FullPath)
        });

        return menus;
    }

    private Result CreateEverythingNotRunningResult()
    {
        return new Result
        {
            Title = "Everything が起動していません (Everything is not running)",
            SubTitle = "voidtools Everything を起動すると高速ファイル検索が利用できます",
            IcoPath = _iconPath,
            Action = _ => TryLaunchEverything()
        };
    }

    private static bool OpenPath(string fullPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool OpenContainingFolder(string fullPath)
    {
        try
        {
            if (Directory.Exists(fullPath) && fullPath.Length <= 3)
            {
                Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
                return true;
            }

            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
            {
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool CopyPathToClipboard(string fullPath)
    {
        try
        {
            if (Application.Current?.Dispatcher != null)
            {
                Application.Current.Dispatcher.Invoke(() => Clipboard.SetDataObject(fullPath));
            }
            else
            {
                Clipboard.SetDataObject(fullPath);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLaunchEverything()
    {
        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything", "Everything.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Everything", "Everything.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything 1.5a", "Everything64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Everything", "Everything.exe")
        };

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    return true;
                }
                catch { }
            }
        }

        return false;
    }

    private void UpdateIconPath(Theme theme)
    {
        _iconPath = (theme == Theme.Light || theme == Theme.HighContrastWhite)
            ? "Images\\everything.light.png"
            : "Images\\everything.dark.png";
    }

    private void OnThemeChanged(Theme currentTheme, Theme newTheme) => UpdateIconPath(newTheme);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_context?.API != null)
        {
            _context.API.ThemeChanged -= OnThemeChanged;
        }

        _ipcClient?.Dispose();
        _ipcClient = null;
        GC.SuppressFinalize(this);
    }
}
