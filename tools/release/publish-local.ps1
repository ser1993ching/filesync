<#
.SYNOPSIS
  一键发布：把启动器、界面、后台服务发布到**同一个目录**，并生成分发包。

.DESCRIPTION
  待办清单 #1（单 exe 分流）的落地前提是「三个 exe 在同一个文件夹里」：

    FileSync.exe        ← 用户双击的图标（启动器，按参数分流）
    FileSync.Ui.exe     ← 界面进程
    FileSync.Host.exe   ← 后台服务进程（托盘图标在这里）

  三个项目各自 publish 到同一个 -OutputDir 即可；框架依赖模式下共享的
  运行时不会被复制三份（自包含模式请用 -SelfContained，会大很多，但用户机器上
  不需要预装 .NET 运行时）。

  默认发布到仓库根的 Publish\<Configuration>\（不是 artifacts\ —— artifacts\ 是构建中间产物，
  Publish\ 专放可分发的发布程序；两者都被 .gitignore 忽略）。

  发布后还会：
    · 把用户文档（README / 使用手册 / 已知限制 / 恢复手册）拷到 docs\；
    · 写一份 VERSION.txt（版本 + 提交 + 构建方式 + 升级步骤）；
    · 加 -Package 时把整个目录压成 zip（放在 OutputDir 的上一级）。

.EXAMPLE
  pwsh -File tools/release/publish-local.ps1
  pwsh -File tools/release/publish-local.ps1 -Package
  pwsh -File tools/release/publish-local.ps1 -SelfContained -Runtime win-x64 -Package
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$OutputDir = '',
    [switch]$SelfContained,
    [string]$Runtime = '',
    [switch]$Package
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "Publish\$Configuration"
}
else {
    $OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
}

$projects = @(
    'src\FileSync.Launcher\FileSync.Launcher.csproj',
    'src\FileSync.Ui\FileSync.Ui.csproj',
    'src\FileSync.Host\FileSync.Host.csproj'
)

$publishArgs = @('publish', '--nologo', '-c', $Configuration, '-o', $OutputDir)

if ($SelfContained) {
    if ([string]::IsNullOrWhiteSpace($Runtime)) {
        $Runtime = 'win-x64'
    }

    $publishArgs += @('--self-contained', 'true', '-r', $Runtime)
}

foreach ($project in $projects) {
    $path = Join-Path $repoRoot $project
    Write-Host "== publish $project -> $OutputDir"

    & dotnet @publishArgs $path
    if ($LASTEXITCODE -ne 0) {
        throw "发布失败：$project（退出码 $LASTEXITCODE）"
    }
}

Write-Host ""
Write-Host "发布完成：$OutputDir"
Get-ChildItem -Path $OutputDir -Filter '*.exe' | ForEach-Object { Write-Host ("  {0}  {1:N0} 字节" -f $_.Name, $_.Length) }

# ------------------------------------------------------------------ 用户文档

$userDocs = @('README.md', 'docs\使用手册.md', 'docs\已知限制.md', 'docs\恢复手册.md')
$docsOut = Join-Path $OutputDir 'docs'
New-Item -ItemType Directory -Force -Path $docsOut | Out-Null

foreach ($doc in $userDocs) {
    $source = Join-Path $repoRoot $doc
    if (Test-Path $source) {
        Copy-Item -Path $source -Destination (Join-Path $docsOut (Split-Path $doc -Leaf)) -Force
    }
}

# ------------------------------------------------------------------ VERSION.txt

$version = '0.0.0'
$propsPath = Join-Path $repoRoot 'Directory.Build.props'
if (Test-Path $propsPath) {
    $match = Select-String -Path $propsPath -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
    if ($null -ne $match) {
        $version = $match.Matches[0].Groups[1].Value
    }
}

$commit = 'unknown'
try {
    $commitText = & git -C $repoRoot rev-parse --short HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($commitText)) {
        $commit = $commitText.Trim()
    }
}
catch {
    $commit = 'unknown'
}

if ($SelfContained) {
    $runtimeLabel = $Runtime
    $kind = 'self-contained'
}
else {
    $runtimeLabel = 'win-x64 (需 .NET 11 运行时)'
    $kind = 'framework-dependent'
}

$versionLines = @(
    "FileSync $version",
    "commit: $commit",
    "configuration: $Configuration",
    "runtime: $runtimeLabel",
    "kind: $kind",
    "built: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')",
    "",
    "运行：双击 FileSync.exe（后台服务没在跑会自动拉起，带托盘图标；界面已开着会把老窗口叫到前台）。",
    "命令行：FileSync.exe version / doctor / task add …（直接转交后台服务，不用先敲 host）。",
    "文档：docs\使用手册.md、docs\已知限制.md、docs\恢复手册.md、README.md。",
    "升级：托盘右键「退出 FileSync 后台服务」→ 覆盖本目录文件 → 重新双击 FileSync.exe；任务配置与状态数据不在本目录，不受影响。"
)

$versionPath = Join-Path $OutputDir 'VERSION.txt'
[System.IO.File]::WriteAllLines($versionPath, $versionLines, (New-Object System.Text.UTF8Encoding($false)))

# ------------------------------------------------------------------ 打包（zip）

if ($Package) {
    if ($SelfContained) {
        $runtimeTag = $Runtime
    }
    else {
        $runtimeTag = 'win-x64'
    }

    $zipName = "FileSync-$version-$runtimeTag-$kind.zip"
    $zipPath = Join-Path (Split-Path $OutputDir -Parent) $zipName

    if (Test-Path $zipPath) {
        Remove-Item $zipPath -Force
    }

    Compress-Archive -Path (Join-Path $OutputDir '*') -DestinationPath $zipPath -Force
    $size = (Get-Item $zipPath).Length
    Write-Host ("打包完成：{0}（{1:N0} 字节）" -f $zipPath, $size)
}
