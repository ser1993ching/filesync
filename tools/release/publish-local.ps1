<#
.SYNOPSIS
  一键发布：把启动器、界面、后台服务发布到**同一个目录**。

.DESCRIPTION
  待办清单 #1（单 exe 分流）的落地前提是「三个 exe 在同一个文件夹里」：

    FileSync.exe        ← 用户双击的图标（启动器，按参数分流）
    FileSync.Ui.exe     ← 界面进程
    FileSync.Host.exe   ← 后台服务进程（托盘图标在这里）

  三个项目各自 publish 到同一个 -OutputDir 即可；框架依赖模式下共享的
  运行时不会被复制三份（自包含模式请用 -SelfContained，会大很多）。

.EXAMPLE
  pwsh -File tools/publish/publish-local.ps1
  pwsh -File tools/publish/publish-local.ps1 -SelfContained -Runtime win-x64
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$OutputDir = '',
    [switch]$SelfContained,
    [string]$Runtime = ''
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "artifacts\publish\$Configuration"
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
