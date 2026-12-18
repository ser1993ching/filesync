# 「先开 UI、后起 Host」的重连验收：验证窗口拿回焦点时会自动重试，不需要手动 F5。
#
# 背景（WORKLOG §82）：调试时的真实顺序是「先起 UI（Host 还没跑）→ 去另一个终端起 Host
# → 回来看窗口」。修之前这一步之后必须手动按 F5，否则一直挂着「连不上 Host」。
# 修法是把重试钉在 WM_SETFOCUS 上（规范 §4 禁止定时器，焦点事件同样能覆盖这个场景）。
#
# 用法：
#   dotnet build FileSync.sln --nologo
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools/ui-check/run-ui-reconnect.ps1

param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$TempDir = (Join-Path $env:TEMP 'filesync-ui-reconnect')
)

$ErrorActionPreference = 'Stop'

$log = Join-Path $TempDir 'run.log'
New-Item -ItemType Directory -Force -Path $TempDir | Out-Null

function Log([string]$m) {
    $line = ((Get-Date).ToString('HH:mm:ss.fff') + ' ' + $m)
    Write-Host $line
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
}

function Check([bool]$cond, [string]$msg) {
    if ($cond) {
        Log ('PASS ' + $msg)
    } else {
        Log ('FAILED: ASSERT FAILED: ' + $msg)
        throw ('ASSERT FAILED: ' + $msg)
    }
}

# 同样的 UiProbe 互操作（FindByClass / Visible / Foreground / Key / Print）。
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class UiProbe
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    public static IntPtr FindByClass(string cls) { return FindWindowW(cls, null); }
    public static bool Visible(IntPtr h) { return IsWindowVisible(h); }
    public static bool Foreground(IntPtr h) { ShowWindow(h, 9); return SetForegroundWindow(h); }
    public static void Key(IntPtr h, int vk) { PostMessage(h, 0x0100, new IntPtr(vk), IntPtr.Zero); }
    public static void Char(IntPtr h, int ch) { PostMessage(h, 0x0102, new IntPtr(ch), new IntPtr(1)); }
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    public static bool ClientRect(IntPtr h, out RECT r) { return GetClientRect(h, out r); }
    public static bool Print(IntPtr h, IntPtr hdc, uint flags) { return PrintWindow(h, hdc, flags); }

    /// <summary>统计画面里「危险红」(#C0392B) 的像素数 —— 只有错误文案用这个颜色。</summary>
    public static int DangerPixels(IntPtr h)
    {
        RECT r;
        if (!GetClientRect(h, out r)) { return -1; }
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        if (w <= 0 || ht <= 0) { return -1; }

        using (var bmp = new System.Drawing.Bitmap(w, ht))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                bool ok = Print(h, hdc, 0);
                g.ReleaseHdc(hdc);
                if (!ok) { return -1; }
            }

            int count = 0;
            for (int y = 0; y < ht; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.R == 0xC0 && c.G == 0x39 && c.B == 0x2B) { count++; }
                }
            }

            return count;
        }
    }
}
'@

$data = Join-Path $TempDir 'data'
$hostDll = Join-Path $RepoRoot 'artifacts\bin\FileSync.Host\debug\FileSync.Host.dll'
$uiExe = Join-Path $RepoRoot 'artifacts\bin\FileSync.Ui\debug\FileSync.Ui.exe'
$pipe = 'FileSync.ReconnectCheck.' + [Guid]::NewGuid().ToString('N')

New-Item -ItemType Directory -Force -Path $data | Out-Null

if (-not (Test-Path -LiteralPath $hostDll)) { throw "找不到 $hostDll（先跑 dotnet build）。" }
if (-not (Test-Path -LiteralPath $uiExe)) { throw "找不到 $uiExe（先跑 dotnet build）。" }

Get-Process -Name 'FileSync.Ui' -ErrorAction SilentlyContinue | ForEach-Object { Stop-Process -Id $_.Id -Force }
Start-Sleep -Milliseconds 400

function Wait-Window([int]$timeoutMs = 20000) {
    $deadline = [Environment]::TickCount64 + $timeoutMs
    do {
        $h = [UiProbe]::FindByClass('FileSyncUiWindow')
        if ($h -ne [IntPtr]::Zero -and [UiProbe]::Visible($h)) { return $h }
        Start-Sleep -Milliseconds 200
    } while ([Environment]::TickCount64 -lt $deadline)
    return [IntPtr]::Zero
}

function Focus([IntPtr]$h) {
    # 先把焦点挪到别处，再挪回来 —— 这样才会真的产生一次 WM_SETFOCUS。
    [UiProbe]::Foreground($h) | Out-Null
    Start-Sleep -Milliseconds 200
    [UiProbe]::Key($h, 0x28) | Out-Null  # 下移一行（只动光标，不发任何请求）
    Start-Sleep -Milliseconds 200
}

function KeyInt([IntPtr]$h, [int]$vk) {
    [UiProbe]::Key($h, $vk)
    Start-Sleep -Milliseconds 250
}

function TypeText([IntPtr]$h, [string]$text) {
    foreach ($ch in $text.ToCharArray()) {
        [UiProbe]::Char($h, [int][char]$ch)
        Start-Sleep -Milliseconds 20
    }

    Start-Sleep -Milliseconds 150
}

$ui = $null
$hostProc = $null

try {
    # ── 第 1 步：先起 UI，此时 Host 还没跑 ────────────────────────────────
    Log 'step 1: start UI BEFORE host (expect connect failure state)'
    $ui = Start-Process -FilePath $uiExe -ArgumentList @('--pipe', $pipe) -PassThru
    $h = Wait-Window
    Check ($h -ne [IntPtr]::Zero) 'UI window appeared'

    Start-Sleep -Milliseconds 1500

    # ★ 前提断言：Host 没跑时列表区必须真的画出了「连不上」的红字。
    #   没有这一步，后面「连上了」的断言可能是空转（窗口本来就没进过错误态）。
    $dangerBefore = [UiProbe]::DangerPixels($h)
    Log ('danger pixels before host = ' + $dangerBefore)
    Check ($dangerBefore -gt 0) 'UI is in the connect-failure state before host starts'

    Focus $h

    # ── 第 2 步：起 Host ─────────────────────────────────────────────────
    Log 'step 2: start host now'
    $hostProc = Start-Process -FilePath 'dotnet' `
        -ArgumentList @($hostDll, '--data-root', $data, 'ipc', 'serve', '--pipe', $pipe) `
        -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $TempDir 'host-out.log') `
        -RedirectStandardError (Join-Path $TempDir 'host-err.log')
    Start-Sleep -Milliseconds 1800
    Check (-not $hostProc.HasExited) 'host is alive'

    # ── 第 3 步：把焦点挪开再挪回，**不按 F5** ────────────────────────────
    Log 'step 3: move focus away and back (no F5 pressed)'
    $other = Start-Process -FilePath 'notepad.exe' -PassThru
    Start-Sleep -Milliseconds 1200

    [UiProbe]::Foreground($h) | Out-Null
    Start-Sleep -Milliseconds 1500   # 给 UI 时间在 WM_SETFOCUS 里重连

    if (-not $other.HasExited) { $other.Kill() }

    # ★ 核心断言：错误文案必须消失 —— 而且到这一步为止**没按过 F5**。
    $dangerAfter = [UiProbe]::DangerPixels($h)
    Log ('danger pixels after focus-back = ' + $dangerAfter)
    Check ($dangerAfter -eq 0) 'connect-error text disappeared on focus (auto reconnect, no F5)'

    # ── 第 4 步：连上了就能干活 —— 按 N 新建配置必须能进配置页 ────────────
    Log 'step 4: UI must be usable now (N opens the new-config screen)'
    [UiProbe]::Key($h, 0x4E)
    Start-Sleep -Milliseconds 900

    # ★ 不能用 Esc 来探测：空的任务列表上 Esc 就是「退出」，窗口会消失，
    #   那会把「重连失败」和「我把它按关了」混成同一个现象（第一次写就踩到了）。
    Check ([UiProbe]::Visible($h)) 'UI still visible after reconnect + N'

    Log 'step 5: fill a minimal config and save (only works if the pipe is live)'
    $rootA = Join-Path $TempDir 'A'
    $rootB = Join-Path $TempDir 'B'
    New-Item -ItemType Directory -Force -Path $rootA, $rootB | Out-Null

    # 选中落在 name(1) → Enter 编辑 → 输入 → Enter 提交；下两行是 rootA / rootB。
    KeyInt $h 0x0D
    TypeText $h 'reconnect-check'
    KeyInt $h 0x0D

    KeyInt $h 0x28
    KeyInt $h 0x0D
    TypeText $h $rootA
    KeyInt $h 0x0D

    KeyInt $h 0x28
    KeyInt $h 0x0D
    TypeText $h $rootB
    KeyInt $h 0x0D

    # 保存（一切写入都经 Host 校验，所以存得进去就说明管道真的活着）
    KeyInt $h 0x53
    Start-Sleep -Milliseconds 1600

    $tasksJson = Join-Path $data 'tasks.json'
    Check (Test-Path -LiteralPath $tasksJson) 'config persisted by host (UI really connected)'

    $raw = Get-Content -LiteralPath $tasksJson -Raw
    Check ($raw -match 'reconnect-check') 'saved task name reached the host'

    Log 'step 6: clean up: Esc back to list, Esc again exits'
    [UiProbe]::Key($h, 0x1B)   # 配置页不脏 → 直接回列表
    Start-Sleep -Milliseconds 500
    [UiProbe]::Key($h, 0x1B)   # 列表上 Esc = 退出
    Start-Sleep -Milliseconds 1200
    Check ($ui.HasExited -or -not [UiProbe]::Visible($h)) 'UI exited cleanly'

    Log 'ALL RECONNECT CHECKS PASSED'
}
finally {
    if ($ui -and -not $ui.HasExited) { $ui.Kill() }
    if ($hostProc -and -not $hostProc.HasExited) { $hostProc.Kill() }
}
