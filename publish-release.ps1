# ==============================================================================
# PowerLessToy GitHub Release Publisher Script
# ==============================================================================

[CmdletBinding()]
param (
    [string]$Tag = "v0.3.0",
    [string]$DistDir = (Join-Path $PSScriptRoot "dist")
)

$ErrorActionPreference = "Stop"

Write-Host "Creating/Updating GitHub Release for tag: $Tag"

$notes = @"
# PowerLessToy $Tag

PowerLessToy は、Windows 10/11 向けの軽量かつ高機能な PowerToys 拡張プラグイン & ユーティリティ集です（.NET 10.0 / Windows 11 24H2 対応）。

## 🌟 今回のアップデート内容 ($Tag)

### 1. 🔍 Everything Search プラグイン新規追加
- **ネイティブ DLL 不要 (純 C# IPC)**: 起動中の Everything (1.4 / 1.5a) へ Win32 ``WM_COPYDATA`` で直接クエリし、PowerToys Run からミリ秒単位でファイルを検索。
- グローバル検索（``IsGlobal: true``）および ``ev`` キーワード検索の両方に対応。ファイル起動・フォルダを開く・パスコピーに対応。

### 2. 📁 AccessHistory 大幅改善
- **起動時ヒストリー初期取り込み**: ``Recent`` フォルダ内の既存 ``.lnk`` を自動スキャンして履歴を復元。
- **WSL (Ubuntu 26.04 等) & SMB 精度向上**: ``WScript.Shell`` をネイティブ Win32 ``IShellLinkW`` + ``LocationURL`` 解析へ刷新し、``\\wsl.localhost\...`` やネットワーク共有を確実に記録。
- **単一収集ロック & SQLite WAL**: プラグインと常駐アプリの二重記録・DBロックを解消し、表示上限を100件に拡張。

### 3. 🔔 NotifyPosition 2.0 修正
- **高 DPI 座標補正**: ``GetDpiForMonitor`` による物理ピクセル→WPF DIP 変換を導入し、高倍率ディスプレイで中央上部通知が右上へずれる問題を修正。
- **アクリル透過 & 通知取得改善**: 透過ウィンドウでの DWM 競合を解消、WinRT 権限取得後はウィンドウ走査フォールバックを自動停止、Sparse Package 登録スクリプトに ``-ExternalLocation`` を追加。

### 4. 🔄 VirtualDesktopLoop 安定化
- 低レベルキーボードフック内での同期 COM 呼び出しを廃止し、専用 STA スレッドへ非同期ディスパッチ。タスクバー最小化や自己送信キーの再フックを解消。

### 5. 🚀 PowerShell 実行ポリシー不要のネイティブインストーラー (``PowerLessToy.Installer.exe``)
- ``.ps1`` スクリプトの実行ポリシー変更や管理者権限なしで、そのままダブルクリックして全プラグインを導入・更新可能。

## 📦 対応アーキテクチャ
- **Windows 10 / 11 x64** (Intel / AMD): ``PowerLessToy-$Tag-win-x64.zip``（推奨）
- **Windows 11 ARM64**: ``PowerLessToy-$Tag-win-arm64.zip``

## 🚀 インストール手順 (Quick Install)
1. 動作環境に合わせたアーカイブ（x64 PC なら ``PowerLessToy-$Tag-win-x64.zip``）をダウンロードして展開します。
2. 展開フォルダ直下の **``PowerLessToy.Installer.exe``** をダブルクリックして実行します（PowerShell の実行ポリシー変更は不要です）。
"@

# Check if release exists
& gh release view $Tag 2>$null | Out-Null
$exists = ($LASTEXITCODE -eq 0)

$zipFiles = @(Get-ChildItem -Path (Join-Path $DistDir "*.zip") | ForEach-Object { $_.FullName })
Write-Host "Found $($zipFiles.Count) release packages to upload."

$notesFile = Join-Path ([System.IO.Path]::GetTempPath()) "release_notes_$Tag.md"
[System.IO.File]::WriteAllText($notesFile, $notes, [System.Text.Encoding]::UTF8)

if ($exists) {
    Write-Host "Release $Tag already exists, uploading assets..."
    & gh release upload $Tag $zipFiles --clobber
} else {
    Write-Host "Creating release $Tag..."
    & gh release create $Tag $zipFiles --title "PowerLessToy $Tag" --notes-file $notesFile
}
