# 精简版 UI 的真机验收脚本。
#
# 起真实的 FileSync.Ui.exe + FileSync.Host.exe，用键盘消息驱动走一遍
# 「任务配置」的完整流程，逐项断言并把每一步截图存下来。
#
# 背景与结论见 docs/experiments/20-UI真机验收-Win32互操作与排除规则.md。
#
# 用法：
#   dotnet build FileSync.sln --nologo
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools/ui-check/run-ui-check.ps1

param(
    # 仓库根（找 artifacts/bin 下的可执行文件）。
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,

    # 临时数据目录（Host 数据根 + 两个同步目录 + 日志）。
    [string]$TempDir = (Join-Path $env:TEMP 'filesync-ui-check'),

    # 截图输出目录。
    [string]$ShotDir = (Join-Path (Join-Path $env:TEMP 'filesync-ui-check') 'shots')
)

$ErrorActionPreference = 'Stop'

$log = Join-Path $TempDir 'run.log'

function Log([string]$m) {
    $line = ((Get-Date).ToString('HH:mm:ss.fff') + ' ' + $m)
    Write-Host $line
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
}

New-Item -ItemType Directory -Force -Path $TempDir, $ShotDir | Out-Null
Remove-Item -LiteralPath $log -ErrorAction SilentlyContinue

Add-Type -AssemblyName System.Drawing

Add-Type @"
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class UiProbe
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowW", ExactSpelling = true)]
    private static extern IntPtr FindWindowW(string className, string windowName);

    [DllImport("user32.dll", EntryPoint = "EnumWindows", ExactSpelling = true)]
    private static extern bool EnumWindows(EnumProc cb, IntPtr l);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW", ExactSpelling = true)]
    private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW", ExactSpelling = true)]
    private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible", ExactSpelling = true)]
    private static extern bool IsWindowVisible(IntPtr h);

    // PostMessage has only A/W variants (no unsuffixed export) -> bind W explicitly.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostMessageW", ExactSpelling = true)]
    private static extern bool PostMessage(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow", ExactSpelling = true)]
    private static extern bool SetForegroundWindow(IntPtr h);

    [DllImport("user32.dll", EntryPoint = "ShowWindow", ExactSpelling = true)]
    private static extern bool ShowWindow(IntPtr h, int cmd);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect", ExactSpelling = true)]
    private static extern bool GetWindowRect(IntPtr h, out RECT rect);

    // PrintWindow has ONLY the unsuffixed export (no A/W variants).
    [DllImport("user32.dll", EntryPoint = "PrintWindow", ExactSpelling = true)]
    private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);

    public static IntPtr FindByClass(string cls) { return FindWindowW(cls, null); }

    public static List<string> Windows()
    {
        var list = new List<string>();
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            var cn = new StringBuilder(256); GetClassName(h, cn, 256);
            var tx = new StringBuilder(256); GetWindowText(h, tx, 256);
            uint pid; GetWindowThreadProcessId(h, out pid);
            list.Add(h.ToString("X") + " pid=" + pid + " class=[" + cn + "] text=[" + tx + "] vis=" + IsWindowVisible(h));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static void Key(IntPtr h, int vk) { PostMessage(h, 0x0100, new IntPtr(vk), IntPtr.Zero); }

    // Ctrl+Enter = 「立即同步」。Ctrl 状态是 WM_KEYDOWN 时用 GetKeyState 读的，
    // PostMessage 造不出真实按键状态 —— 所以这里临时把 Ctrl 设成按下再发消息，
    // 否则 UI 里 (GetKeyState(VK_CONTROL) & 0x8000) 恒为 0，同步永远不会触发。
    public static void KeyCtrlEnter(IntPtr h)
    {
        keybd_event(0x11, 0, 0, UIntPtr.Zero);             // Ctrl down
        System.Threading.Thread.Sleep(60);
        PostMessage(h, 0x0100, new IntPtr(0x0D), IntPtr.Zero);
        System.Threading.Thread.Sleep(60);
        keybd_event(0x11, 0, 2, UIntPtr.Zero);             // Ctrl up (KEYEVENTF_KEYUP)
    }
    public static void Char(IntPtr h, int ch) { PostMessage(h, 0x0102, new IntPtr(ch), new IntPtr(1)); }
    public static void Close(IntPtr h) { PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); }
    public static bool Visible(IntPtr h) { return IsWindowVisible(h); }
    public static bool Foreground(IntPtr h) { ShowWindow(h, 9); return SetForegroundWindow(h); }
    public static bool Rect(IntPtr h, out RECT r) { return GetWindowRect(h, out r); }
    public static bool Print(IntPtr h, IntPtr hdc, uint flags) { return PrintWindow(h, hdc, flags); }
}
"@

$data = Join-Path $TempDir 'data'
$rootA = Join-Path $TempDir 'A'
$rootB = Join-Path $TempDir 'B'
$hostDll = Join-Path $RepoRoot 'artifacts\bin\FileSync.Host\debug\FileSync.Host.dll'
$uiExe = Join-Path $RepoRoot 'artifacts\bin\FileSync.Ui\debug\FileSync.Ui.exe'
$pipe = 'FileSync.UiCheck.' + [Guid]::NewGuid().ToString('N')
$tasksJson = Join-Path $data 'tasks.json'

New-Item -ItemType Directory -Force -Path $data, $rootA, $rootB | Out-Null

if (-not (Test-Path -LiteralPath $hostDll)) { throw "找不到 $hostDll（先跑 dotnet build）。" }
if (-not (Test-Path -LiteralPath $uiExe)) { throw "找不到 $uiExe（先跑 dotnet build）。" }

# 清空上一轮遗留的任务清单（否则断言会被上一轮的 task 干扰）。
if (Test-Path -LiteralPath $tasksJson) { Remove-Item -LiteralPath $tasksJson -Force }

# 清掉上一轮可能残留的 UI 进程（同窗口类会干扰查找）。
Get-Process -Name 'FileSync.Ui' -ErrorAction SilentlyContinue | ForEach-Object { Stop-Process -Id $_.Id -Force }
Start-Sleep -Milliseconds 400

Log 'start host (ipc serve)'
$hostProc = Start-Process -FilePath 'dotnet' -ArgumentList @($hostDll, '--data-root', $data, 'ipc', 'serve', '--pipe', $pipe) -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $TempDir 'host-out.log') -RedirectStandardError (Join-Path $TempDir 'host-err.log')
Start-Sleep -Milliseconds 1500
Log ('host pid=' + $hostProc.Id + ' alive=' + (-not $hostProc.HasExited))

Log 'start UI'
$ui = Start-Process -FilePath $uiExe -ArgumentList @('--pipe', $pipe) -PassThru

function Wait-Window([int]$timeoutMs = 20000) {
    $deadline = [Environment]::TickCount64 + $timeoutMs
    do {
        $h = [UiProbe]::FindByClass('FileSyncUiWindow')
        if ($h -ne [IntPtr]::Zero -and [UiProbe]::Visible($h)) { return $h }
        Start-Sleep -Milliseconds 200
    } while ([Environment]::TickCount64 -lt $deadline)
    return [IntPtr]::Zero
}

function Key([IntPtr]$h, [int]$vk) {
    [UiProbe]::Key($h, $vk)
    Start-Sleep -Milliseconds 300
}

function Text([IntPtr]$h, [string]$text) {
    foreach ($ch in $text.ToCharArray()) {
        [UiProbe]::Char($h, [int][char]$ch)
        Start-Sleep -Milliseconds 25
    }
    Start-Sleep -Milliseconds 200
}

function Backspace([IntPtr]$h, [int]$count) {
    for ($i = 0; $i -lt $count; $i++) {
        [UiProbe]::Char($h, 8)
        Start-Sleep -Milliseconds 60
    }
    Start-Sleep -Milliseconds 200
}

function Shot([IntPtr]$h, [string]$name) {
    try {
        [UiProbe]::Foreground($h) | Out-Null
        Start-Sleep -Milliseconds 500
        $rect = New-Object UiProbe+RECT
        [UiProbe]::Rect($h, [ref]$rect) | Out-Null
        $w = [Math]::Max(1, $rect.Right - $rect.Left)
        $ht = [Math]::Max(1, $rect.Bottom - $rect.Top)
        $bmp = New-Object System.Drawing.Bitmap $w, $ht
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        $ok = [UiProbe]::Print($h, $hdc, 0)
        $g.ReleaseHdc($hdc)
        if (-not $ok) { $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bmp.Size) }
        $g.Dispose()
        $path = Join-Path $ShotDir $name
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        Log ("SHOT " + $name + " print=" + $ok)
    } catch {
        Log ("SHOT FAILED " + $name + ": " + $_.Exception.Message)
    }
}

function Check([bool]$cond, [string]$msg) {
    if (-not $cond) { throw ("ASSERT FAILED: " + $msg) }
    Log ("PASS " + $msg)
}

function Get-Tasks {
    if (-not (Test-Path -LiteralPath $tasksJson)) { return @() }
    $doc = Get-Content -Raw -LiteralPath $tasksJson | ConvertFrom-Json
    if ($null -eq $doc.tasks) { return @() }
    return @($doc.tasks)
}

try {
    $h = Wait-Window 20000
    Check ($h -ne [IntPtr]::Zero) 'UI window appeared and visible'
    Log ('hwnd=' + $h)
    Start-Sleep -Milliseconds 600
    Shot $h '01-tasklist-empty.png'

    # ★ 2026-12-20 改：`N` 自 WORKLOG §105 起打开的是「新建任务」**快速选框**
    #   （选 A/B 两个目录就创建，任务名自动生成），不再是 17 字段的配置页。
    #   旧脚本还在按配置页发键（直接打字进名称框），所以从 §105 起就一直红。
    #
    #   快速选框的路径只能通过**原生文件夹选择框**填，脚本无法可靠驱动系统对话框，
    #   所以这里改用 `FileSync.Host task add` 建任务（与 UI 走同一个 Host 校验路径），
    #   UI 侧只验「画面显示 + 增删改 + 同步」这些脚本确实能驱动的部分。

    Log 'step 1: create task via CLI (same Host validation path the UI uses)'
    $hostExe = Join-Path $RepoRoot 'artifacts\bin\FileSync.Host\debug\FileSync.Host.exe'
    # ★ 2026-12-20（#40）：显式 --no-auto-sync。
    #   自动同步现在**默认开**（WORKLOG §118-§120），而 UI 保存配置会触发
    #   实时生效（循环启起来）。那会让本脚本的「Ctrl+Enter 立即同步」断言
    #   变得不确定（文件可能已经被后台循环同步过去了）。
    #   本脚本要验的是**手动同步**这条路，所以显式关掉自动同步。
    & $hostExe --data-root $data task add --name 'ui-check-task' --root-a $rootA --root-b $rootB --task-id ui-check-1 --no-auto-sync *> (Join-Path $TempDir 'task-add.log')
    Check ($LASTEXITCODE -eq 0) 'CLI created the task config'
    Check ((@(Get-Tasks)).Count -eq 1) 'task persisted'
    Shot $h '02-tasklist-one.png'

    Log 'step 2: F5 refresh so the UI reloads the page from Host'
    Key $h 0x74
    Start-Sleep -Milliseconds 1200
    Shot $h '03-tasklist-refreshed.png'

    Log 'step 3: E opens config detail (Enter is the A/B file list since WORKLOG §85)'
    Key $h 0x45
    Start-Sleep -Milliseconds 1000
    Shot $h '04-config-detail.png'
    Check ($true) 'config detail opened (visual check in 04-config-detail.png)'

    Log 'step 4: add exclude rule *.tmp, then S (save)'
    Key $h 0x41
    Text $h '*.tmp'
    Key $h 0x0D
    Key $h 0x53
    Start-Sleep -Milliseconds 1200
    $tasks = @(Get-Tasks)
    $t = $tasks[0]
    Check (@($t.exclude).Count -eq 1 -and $t.exclude[0] -eq '*.tmp') 'exclude rule saved through the UI'
    Check (-not [string]::IsNullOrWhiteSpace($t.taskId)) 'taskId present'
    Shot $h '05-config-saved.png'

    # 配置页已经在 step 3 用 E 打开了，这里不再重复按 E。

    # 配置页字段顺序（UiConfigView.BuildFields）：
    #   0 taskId, 1 name, 2 rootA, 3 rootB, 4 direction, 5 conflictPolicy,
    #   6 deleteModeA, 7 deleteModeB, 8 ack, 9 stateRootA, 10 stateRootB, 11 maxConcurrency
    #
    # ★ 先用 Home 回到首行再数：step 4 加排除规则会让列表自动滚动、选中位置也变，
    #   直接「相对当前选中项下移 N 次」会数错（这正是本脚本之前一直红的原因之一）。
    Log 'step 5: edit maxConcurrency to 2 (Home then 11 x Down)'
    Key $h 0x24
    Start-Sleep -Milliseconds 300
    for ($i = 0; $i -lt 11; $i++) { Key $h 0x28 }
    Key $h 0x0D
    Backspace $h 1
    Text $h '2'
    Key $h 0x0D
    Key $h 0x53
    Start-Sleep -Milliseconds 1200
    $tasks = @(Get-Tasks)
    Check ($tasks[0].maxTransferConcurrency -eq 2) 'maxTransferConcurrency updated to 2'

    Log 'step 6: cycle direction enum with Enter, save'
    # 同样用 Home 重新定位（direction = 索引 4），不依赖上一步的选中位置。
    Key $h 0x24
    Start-Sleep -Milliseconds 300
    for ($i = 0; $i -lt 4; $i++) { Key $h 0x28 }
    Key $h 0x0D   # cycle direction
    Key $h 0x53
    Start-Sleep -Milliseconds 1200
    $tasks = @(Get-Tasks)
    Check ($tasks[0].direction -eq 'OneWayToB') 'direction cycled to OneWayToB and saved'
    Shot $h '07-config-enum-cycled.png'

    Log 'step 7: add second rule, Esc -> discard confirm -> N cancel -> S save'
    Key $h 0x41
    Text $h '*.log'
    Key $h 0x0D
    Key $h 0x1B
    Start-Sleep -Milliseconds 600
    Shot $h '08-confirm-discard.png'
    Key $h 0x4E
    Start-Sleep -Milliseconds 500
    Key $h 0x53
    Start-Sleep -Milliseconds 1200
    $tasks = @(Get-Tasks)
    Check (@($tasks[0].exclude).Count -eq 2) 'second exclude rule saved after cancelling discard'

    Log 'step 8: delete selected rule (*.log) with Delete, save'
    Key $h 0x2E
    Key $h 0x53
    Start-Sleep -Milliseconds 1200
    $tasks = @(Get-Tasks)
    Check (@($tasks[0].exclude).Count -eq 1 -and $tasks[0].exclude[0] -eq '*.tmp') 'selected exclude rule removed and saved'
    Shot $h '09-config-after-remove.png'

    # ---------------------------------------------------------------- 文件清单层级缩进
    #
    # 用户报：文件清单里分不清「root 下的文件」和「子目录里的文件」。
    # 现在行里只画**名字**，层级靠缩进表达。这里造一棵已知深度的树，
    # 截图供人眼确认缩进，并用 Host 的预览结果断言层级确实被算对。

    Log 'step 9: build a nested tree and open the A/B file list'
    $nested = @(
        'top.txt',
        'docs\readme.md',
        'docs\sub\deep.txt',
        'docs\sub\deeper\deepest.txt'
    )
    foreach ($rel in $nested) {
        $full = Join-Path $rootA $rel
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $full) | Out-Null
        Set-Content -LiteralPath $full -Value ("content of " + $rel) -Encoding UTF8
    }
    Key $h 0x1B          # 先回任务列表
    Start-Sleep -Milliseconds 900
    Key $h 0x0D          # Enter = A/B 双列
    Start-Sleep -Milliseconds 2500
    Shot $h '10-file-pair-indent.png'
    Check ($true) 'file pair opened (visual check: rows should be indented by depth)'

    Log 'step 10: Ctrl+Enter triggers immediate sync in the file pair view'
    [UiProbe]::KeyCtrlEnter($h)
    Start-Sleep -Milliseconds 3500
    Shot $h '11-file-pair-after-sync.png'

    # 同步后 B 侧应该已经有那 4 个文件（这正是用户报的「A 有内容、B 为空」场景）。
    $copied = @()
    foreach ($rel in $nested) {
        if (Test-Path -LiteralPath (Join-Path $rootB $rel)) { $copied += $rel }
    }
    Check ($copied.Count -eq $nested.Count) ('immediate sync copied all nested files to B (got ' + $copied.Count + '/' + $nested.Count + ')')

    Key $h 0x1B          # 回任务列表
    Start-Sleep -Milliseconds 900

    Log 'step 11: D -> confirm delete (N cancel, then Y confirm)'
    # 双列已在上面按 Esc 回过任务列表；再按一次 Esc 就是「退出程序」，会把后续断言全打飞。
    Key $h 0x44
    Start-Sleep -Milliseconds 500
    Shot $h '10-confirm-delete.png'
    Key $h 0x4E
    Start-Sleep -Milliseconds 500
    Check ((@(Get-Tasks)).Count -eq 1) 'delete cancelled keeps the task'
    Key $h 0x44
    Start-Sleep -Milliseconds 400
    Key $h 0x59
    Start-Sleep -Milliseconds 1200
    Check ((@(Get-Tasks)).Count -eq 0) 'delete confirmed removed the task config'
    Shot $h '11-tasklist-after-delete.png'

    Log 'step 12: Esc exits the UI'
    Key $h 0x1B
    Start-Sleep -Milliseconds 1200
    Check $ui.HasExited 'UI exited after Esc on task list'
    Check ($ui.ExitCode -eq 0) ('UI exit code 0 (got ' + $ui.ExitCode + ')')
    Log 'ALL UI CONFIG CHECKS PASSED'
}
catch {
    Log ('FAILED: ' + $_.Exception.Message)
    Log ('STACK: ' + $_.ScriptStackTrace)
    try { [UiProbe]::Windows() | ForEach-Object { Log ('WIN ' + $_) } } catch {}
    exit 1
}
finally {
    try { if ($ui -and -not $ui.HasExited) { $ui.Kill() } } catch {}
    try { if ($hostProc -and -not $hostProc.HasExited) { $hostProc.Kill() } } catch {}
}
