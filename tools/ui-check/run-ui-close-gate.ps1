# 内存门禁 G3（WORKLOG §151.7 / §157）：Ui 关窗后不允许有存活的 FileSync 进程。
#
# 依据：L4 已实现「关窗即退」（src/FileSync.Ui/Win32Window.cs 的 WM_CLOSE → DestroyWindow
# → PostQuitMessage）。本探针用真实进程验证这条链路：
#   1. 启动 FileSync.Ui.exe（不启动 Host）；
#   2. 等窗口出现（类名 FileSyncUiWindow）；
#   3. 发 WM_CLOSE；
#   4. 5 秒内进程必须退干净 —— 存活 FileSync* 进程数 > 0 即失败。
#
# 用法：
#   dotnet build FileSync.sln --nologo
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools/ui-check/run-ui-close-gate.ps1

param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$TempDir = (Join-Path $env:TEMP 'filesync-ui-close-gate'),
    [int]$TimeoutSeconds = 5
)

$ErrorActionPreference = 'Stop'

$uiExe = Join-Path $RepoRoot 'artifacts\bin\FileSync.Ui\debug\FileSync.Ui.exe'
if (-not (Test-Path $uiExe)) {
    Write-Host "FAILED: 找不到 $uiExe（先 dotnet build FileSync.sln）"
    exit 1
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class CloseGate
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    public static IntPtr FindByClass(string cls) { return FindWindowW(cls, null); }
    public static bool Visible(IntPtr h) { return IsWindowVisible(h); }
    public static bool Close(IntPtr h) { return PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); }
}
'@

function CountFileSyncProcesses {
    @(Get-Process | Where-Object { $_.ProcessName -like 'FileSync*' }).Count
}

# 干净起点：不该有遗留的 FileSync 进程（有就先如实报告并清场）。
$before = @(Get-Process | Where-Object { $_.ProcessName -like 'FileSync*' })
if ($before.Count -gt 0) {
    Write-Host ("WARN: 启动前已有 {0} 个 FileSync 进程：{1}" -f $before.Count, ($before | ForEach-Object { $_.ProcessName + '#' + $_.Id }) -join ', ')
    $before | Stop-Process -Force
    Start-Sleep -Milliseconds 500
}

$ui = Start-Process -FilePath $uiExe -PassThru
try {
    $deadline = (Get-Date).AddSeconds(15)
    $hwnd = [IntPtr]::Zero
    while ((Get-Date) -lt $deadline) {
        $hwnd = [CloseGate]::FindByClass('FileSyncUiWindow')
        if ($hwnd -ne [IntPtr]::Zero -and [CloseGate]::Visible($hwnd)) { break }
        Start-Sleep -Milliseconds 200
    }

    if ($hwnd -eq [IntPtr]::Zero) {
        Write-Host 'FAILED: 15 秒内没等到 FileSyncUiWindow 窗口。'
        exit 1
    }

    Write-Host ('窗口已出现（hwnd=0x{0:X}），发送 WM_CLOSE。' -f $hwnd.ToInt64())
    [CloseGate]::Close($hwnd) | Out-Null

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ((CountFileSyncProcesses) -eq 0) { break }
        Start-Sleep -Milliseconds 250
    }

    $survivors = @(Get-Process | Where-Object { $_.ProcessName -like 'FileSync*' })
    if ($survivors.Count -gt 0) {
        Write-Host ('FAILED: 关窗后仍有 {0} 个 FileSync 进程存活：{1}' -f $survivors.Count, (($survivors | ForEach-Object { $_.ProcessName + '#' + $_.Id }) -join ', '))
        $survivors | Stop-Process -Force
        exit 1
    }

    Write-Host 'PASS 关窗后 FileSync 进程全部退出（G3）。'
    exit 0
}
finally {
    # 兜底清场：探针本身不许留进程。
    Get-Process | Where-Object { $_.ProcessName -like 'FileSync*' } | Stop-Process -Force -ErrorAction SilentlyContinue
}
