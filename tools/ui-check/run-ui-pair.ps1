# 主界面「A/B 双列」真机验收（WORKLOG §85）。
#
# 要验的是一件纯 Win32 的事：**新的文件双列画面能不能真的画出来**。
# 逻辑层已经有 33+40 项单测，但那些测不出「窗口是不是黑的」——
# WORKLOG §81 就是单测全绿、真机整窗纯黑。
#
# 判据用像素直方图而不是人眼看：截图里必须有
#   · 背景白 (#FFFFFF)      —— 不是黑屏
#   · 品牌橙 (#D77800)      —— 选中条 / A→B 箭头
#   · 边框灰 (#CDD4DE)      —— 双列表头下划线
# 三者缺一就说明画面没按预期画出来。
#
# 用法：
#   dotnet build FileSync.sln --nologo
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools/ui-check/run-ui-pair.ps1

param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$TempDir = (Join-Path $env:TEMP 'filesync-ui-pair')
)

$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force -Path $TempDir | Out-Null
$log = Join-Path $TempDir 'run.log'

function Log([string]$m) {
    $line = ((Get-Date).ToString('HH:mm:ss.fff') + ' ' + $m)
    Write-Host $line
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
}

function Check([bool]$cond, [string]$msg) {
    if ($cond) {
        Log ('PASS ' + $msg)
    } else {
        Log ('FAILED: ' + $msg)
        throw ('ASSERT FAILED: ' + $msg)
    }
}

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class PairProbe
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
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    public static IntPtr FindByClass(string cls) { return FindWindowW(cls, null); }
    public static bool Visible(IntPtr h) { return IsWindowVisible(h); }
    public static bool Foreground(IntPtr h) { ShowWindow(h, 9); return SetForegroundWindow(h); }
    public static void Key(IntPtr h, int vk) { PostMessage(h, 0x0100, new IntPtr(vk), IntPtr.Zero); }
    public static void Char(IntPtr h, int ch) { PostMessage(h, 0x0102, new IntPtr(ch), new IntPtr(1)); }

    public struct Histogram { public int White, Accent, BorderStrong, Black, Total; }

    /// <summary>按行切带统计「方向橙 + 冲突黄」的像素数（判断数据行真的画了状态色）。</summary>
    public static int[] RowBands(IntPtr h, int rowsTop, int rowHeight, int count)
    {
        RECT r;
        if (!GetClientRect(h, out r)) { return new int[0]; }
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;

        using (var bmp = new System.Drawing.Bitmap(w, ht))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                PrintWindow(h, hdc, 0);
                g.ReleaseHdc(hdc);
            }

            var result = new int[count];
            for (int i = 0; i < count; i++)
            {
                int y0 = rowsTop + (i * rowHeight);
                int y1 = Math.Min(y0 + rowHeight, ht);
                int n = 0;
                for (int y = Math.Max(0, y0); y < y1; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        var c = bmp.GetPixel(x, y);
                        bool accent = c.R == 0xD7 && c.G == 0x78 && c.B == 0x00;
                        bool accentText = c.R == 0xA8 && c.G == 0x5F && c.B == 0x00;
                        bool warn = c.R == 0x8A && c.G == 0x6D && c.B == 0x00;
                        if (accent || accentText || warn) { n++; }
                    }
                }
                result[i] = n;
            }
            return result;
        }
    }

    public static Histogram Shot(IntPtr h, string savePath)
    {
        RECT r;
        if (!GetClientRect(h, out r)) { throw new InvalidOperationException("GetClientRect failed"); }
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        if (w <= 0 || ht <= 0) { throw new InvalidOperationException("empty client rect"); }

        using (var bmp = new System.Drawing.Bitmap(w, ht))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                bool ok = PrintWindow(h, hdc, 0);
                g.ReleaseHdc(hdc);
                if (!ok) { throw new InvalidOperationException("PrintWindow failed"); }
            }

            var hist = new Histogram { Total = w * ht };
            for (int y = 0; y < ht; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.R == 0xFF && c.G == 0xFF && c.B == 0xFF) { hist.White++; }
                    else if (c.R == 0xD7 && c.G == 0x78 && c.B == 0x00) { hist.Accent++; }
                    else if (c.R == 0xCD && c.G == 0xD4 && c.B == 0xDE) { hist.BorderStrong++; }
                    else if (c.R == 0x00 && c.G == 0x00 && c.B == 0x00) { hist.Black++; }
                }
            }

            bmp.Save(savePath, System.Drawing.Imaging.ImageFormat.Png);
            return hist;
        }
    }
}
'@

$data = Join-Path $TempDir 'data'
$rootA = Join-Path $TempDir 'A'
$rootB = Join-Path $TempDir 'B'
$hostDll = Join-Path $RepoRoot 'artifacts\bin\FileSync.Host\debug\FileSync.Host.dll'
$hostExe = Join-Path $RepoRoot 'artifacts\bin\FileSync.Host\debug\FileSync.Host.exe'
$uiExe = Join-Path $RepoRoot 'artifacts\bin\FileSync.Ui\debug\FileSync.Ui.exe'
$pipe = 'FileSync.PairCheck.' + [Guid]::NewGuid().ToString('N')

if (-not (Test-Path -LiteralPath $hostExe)) { throw "找不到 $hostExe（先跑 dotnet build）。" }
if (-not (Test-Path -LiteralPath $uiExe)) { throw "找不到 $uiExe（先跑 dotnet build）。" }

# 重建一份干净的数据与两侧目录
if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force }
if (Test-Path -LiteralPath $rootA) { Remove-Item -LiteralPath $rootA -Recurse -Force }
if (Test-Path -LiteralPath $rootB) { Remove-Item -LiteralPath $rootB -Recurse -Force }
New-Item -ItemType Directory -Force -Path $data, $rootA, $rootB | Out-Null

# 造出四种状态：仅A / 仅B / 两侧不同 / 一致
Set-Content -LiteralPath (Join-Path $rootA 'only-a.txt') -Value 'aaa' -NoNewline
Set-Content -LiteralPath (Join-Path $rootA 'same.txt') -Value 'same' -NoNewline
Set-Content -LiteralPath (Join-Path $rootB 'same.txt') -Value 'same' -NoNewline
Set-Content -LiteralPath (Join-Path $rootA 'diff.txt') -Value 'version-one' -NoNewline
Set-Content -LiteralPath (Join-Path $rootB 'diff.txt') -Value 'version-two-longer' -NoNewline
Set-Content -LiteralPath (Join-Path $rootB 'only-b.txt') -Value 'bbb' -NoNewline

Get-Process -Name 'FileSync.Ui' -ErrorAction SilentlyContinue | ForEach-Object { Stop-Process -Id $_.Id -Force }
Start-Sleep -Milliseconds 400

Log 'add task'
& $hostExe --data-root $data task add --task-id t1 --name 'PairCheck' --root-a $rootA --root-b $rootB 2>&1 | Out-Null

Log 'start host'
$hostProc = Start-Process -FilePath $hostExe `
    -ArgumentList @('--data-root', $data, 'ipc', 'serve', '--pipe', $pipe) `
    -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $TempDir 'host-out.log') `
    -RedirectStandardError (Join-Path $TempDir 'host-err.log')
Start-Sleep -Milliseconds 1800
Check (-not $hostProc.HasExited) 'host is alive'

Log 'start UI'
$ui = Start-Process -FilePath $uiExe -ArgumentList @('--pipe', $pipe) -PassThru

function Wait-Window([int]$timeoutMs = 20000) {
    $deadline = [Environment]::TickCount64 + $timeoutMs
    do {
        $h = [PairProbe]::FindByClass('FileSyncUiWindow')
        if ($h -ne [IntPtr]::Zero -and [PairProbe]::Visible($h)) { return $h }
        Start-Sleep -Milliseconds 200
    } while ([Environment]::TickCount64 -lt $deadline)
    return [IntPtr]::Zero
}

function Key([IntPtr]$h, [int]$vk, [int]$ms = 300) {
    [PairProbe]::Key($h, $vk)
    Start-Sleep -Milliseconds $ms
}

$shots = Join-Path $TempDir 'shots'
New-Item -ItemType Directory -Force -Path $shots | Out-Null

try {
    $h = Wait-Window
    Check ($h -ne [IntPtr]::Zero) 'UI window appeared'
    [PairProbe]::Foreground($h) | Out-Null
    Start-Sleep -Milliseconds 1200

    # 任务列表本身要正常（不是黑屏）。
    $listShot = Join-Path $shots '01-tasklist.png'
    $listHist = [PairProbe]::Shot($h, $listShot)
    Log ('list: white=' + $listHist.White + ' accent=' + $listHist.Accent + ' black=' + $listHist.Black)
    Check ($listHist.White -gt 1000) 'task list renders white background (not black)'

    # Enter = 进入 A/B 双列主界面
    Log 'press Enter to open the A/B pair screen'
    Key $h 0x0D 2000

    # 预览是 Host 侧异步算的，UI 没有定时器（规范 §4），所以「算完没有」靠用户动作去探。
    # 这里按两下无害的下移键，等价于用户进画面后动了动 —— 数据会在这一步到位。
    Key $h 0x28 700
    Key $h 0x26 700

    $pairShot = Join-Path $shots '02-pair.png'
    $pairHist = [PairProbe]::Shot($h, $pairShot)
    Log ('pair: white=' + $pairHist.White + ' accent=' + $pairHist.Accent + ' borderStrong=' + $pairHist.BorderStrong + ' black=' + $pairHist.Black)

    # ★ 核心断言：不是黑屏
    Check ($pairHist.White -gt 1000) 'pair screen has white background (NOT a black window)'
    Check ($pairHist.Black -lt ($pairHist.Total / 2)) 'pair screen is not mostly black'

    # 表头下划线（双列表头的 BorderStrong 分隔线）
    Check ($pairHist.BorderStrong -gt 100) 'pair screen drew the header separator line'

    # 品牌橙：选中条或 A->B 箭头
    Check ($pairHist.Accent -gt 20) 'pair screen shows accent color (selection bar / A->B arrow)'

    # ★ 更硬的证据：**状态色必须落在数据区的多行里**，而不只是某处有几个橙像素。
    #   只看全局计数是不够的 —— 一屏只有工具条也算「有橙色」。
    #   这里按 22px 行高切带，要求至少两带里有方向色或冲突色。
    $bands = [PairProbe]::RowBands($h, 82, 22, 8)
    Log ('row bands: ' + ($bands -join ' | '))
    $useful = @($bands | Where-Object { $_ -gt 0 }).Count
    Check ($useful -ge 2) 'direction/conflict colors appear in at least two data rows'

    # 抽屉：Tab 打开
    Log 'press Tab to open the drawer'
    Key $h 0x09 1200
    $drawerShot = Join-Path $shots '03-drawer.png'
    $drawerHist = [PairProbe]::Shot($h, $drawerShot)
    Log ('drawer: white=' + $drawerHist.White + ' borderStrong=' + $drawerHist.BorderStrong)
    Check ($drawerHist.White -gt 1000) 'drawer screen still renders'
    Key $h 0x09 600   # 收起

    # 筛选：空格切换隐藏已排除
    Log 'press Space (toggle hide-excluded)'
    Key $h 0x20 800
    $filterShot = Join-Path $shots '04-filter.png'
    $filterHist = [PairProbe]::Shot($h, $filterShot)
    Check ($filterHist.White -gt 1000) 'screen renders after filter toggle'

    # Esc 回任务列表
    Log 'press Esc to return to task list'
    Key $h 0x1B 1000
    Check ([PairProbe]::Visible($h)) 'window still alive after returning to list'

    Log 'ALL PAIR SCREEN CHECKS PASSED'
}
finally {
    if ($ui -and -not $ui.HasExited) { $ui.Kill() }
    if ($hostProc -and -not $hostProc.HasExited) { $hostProc.Kill() }
}
