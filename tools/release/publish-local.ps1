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
  -NativeAot 时默认落到 Publish\<Configuration>-aot\，避免和框架依赖/自包含的旧产物混在一张目录里。

  发布后还会：
    · 把用户文档（README / 使用手册 / 已知限制 / 恢复手册）拷到 docs\；
    · 写一份 VERSION.txt（版本 + 提交 + 构建方式 + 升级步骤）；
    · 加 -Package 时把整个目录压成 zip（放在 OutputDir 的上一级）。

.EXAMPLE
  pwsh -File tools/release/publish-local.ps1
  pwsh -File tools/release/publish-local.ps1 -Package
  pwsh -File tools/release/publish-local.ps1 -SelfContained -Runtime win-x64 -Package
  pwsh -File tools/release/publish-local.ps1 -NativeAot -Runtime win-x64 -Package
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$OutputDir = '',
    [switch]$SelfContained,
    [switch]$NativeAot,
    [string]$Runtime = '',
    [switch]$Package
)

$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------------ 工具函数

function ConvertTo-ZipForwardSlash {
    <#
    .SYNOPSIS
      把 zip 里条目名中的反斜杠改成正斜杠（ZIP 规范要求用 '/'）。
    .DESCRIPTION
      Windows PowerShell 5.1 的 Compress-Archive 写出的条目名带反斜杠（docs\README.md），
      部分解压工具会把它当普通字符、在根目录里造出带反斜杠的文件名。这里做字节级等长替换
      （0x5C -> 0x2F），长度不变所以偏移量、CRC 都不受影响；只改条目名字段，不碰压缩数据。
      PowerShell 7 的 Compress-Archive 本来就写正斜杠，这里是幂等的空操作。
    #>
    param([string]$ZipPath)

    $bytes = [System.IO.File]::ReadAllBytes($ZipPath)
    $length = $bytes.Length
    $patched = 0

    $i = 0
    while ($i -lt ($length - 4)) {
        if ($bytes[$i] -eq 0x50 -and $bytes[$i + 1] -eq 0x4B -and $bytes[$i + 2] -eq 0x03 -and $bytes[$i + 3] -eq 0x04) {
            # 本地文件头：名称长度在 +26，扩展字段长度在 +28，压缩后大小在 +18。
            $nameLen = [BitConverter]::ToUInt16($bytes, $i + 26)
            $extraLen = [BitConverter]::ToUInt16($bytes, $i + 28)
            $compSize = [BitConverter]::ToUInt32($bytes, $i + 18)
            $nameStart = $i + 30
            for ($k = 0; $k -lt $nameLen; $k++) {
                if ($bytes[$nameStart + $k] -eq 0x5C) {
                    $bytes[$nameStart + $k] = 0x2F
                    $patched++
                }
            }
            $i = $nameStart + $nameLen + $extraLen + $compSize
            continue
        }
        if ($bytes[$i] -eq 0x50 -and $bytes[$i + 1] -eq 0x4B -and $bytes[$i + 2] -eq 0x01 -and $bytes[$i + 3] -eq 0x02) {
            # 中央目录头：名称长度在 +28，名称在 +46。
            $nameLen = [BitConverter]::ToUInt16($bytes, $i + 28)
            $extraLen = [BitConverter]::ToUInt16($bytes, $i + 30)
            $commentLen = [BitConverter]::ToUInt16($bytes, $i + 32)
            $nameStart = $i + 46
            for ($k = 0; $k -lt $nameLen; $k++) {
                if ($bytes[$nameStart + $k] -eq 0x5C) {
                    $bytes[$nameStart + $k] = 0x2F
                    $patched++
                }
            }
            $i = $nameStart + $nameLen + $extraLen + $commentLen
            continue
        }
        $i++
    }

    if ($patched -gt 0) {
        [System.IO.File]::WriteAllBytes($ZipPath, $bytes)
    }
    return $patched
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

if ($SelfContained -and $NativeAot) {
    throw '参数互斥：-SelfContained 与 -NativeAot 不能同时给（NativeAOT 产物本身就是自包含的原生 exe）。'
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    if ($NativeAot) {
        $OutputDir = Join-Path $repoRoot "Publish\$Configuration-aot"
    }
    else {
        $OutputDir = Join-Path $repoRoot "Publish\$Configuration"
    }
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

if ($SelfContained -or $NativeAot) {
    if ([string]::IsNullOrWhiteSpace($Runtime)) {
        $Runtime = 'win-x64'
    }

    if ($SelfContained) {
        $publishArgs += @('--self-contained', 'true', '-r', $Runtime)
    }
    else {
        # NativeAOT：编成本机原生 exe，自带运行时，用户机器不需要预装 .NET。
        # （AOT 的 .pdb 是 ILC 生成的完整符号文件，Host 一个就 42 MB；打包时单独排除。）
        $publishArgs += @('-p:PublishAot=true', '-r', $Runtime)
    }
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

if ($NativeAot) {
    $runtimeLabel = "$Runtime (NativeAOT 原生代码，自带运行时)"
    $kind = 'native-aot'
}
elseif ($SelfContained) {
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
    if ($SelfContained -or $NativeAot) {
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

    if ($NativeAot) {
        # NativeAOT 的 .pdb 是 ILC 生成的完整符号文件（Host 一个就 42 MB，比 exe 还大 4 倍），
        # 分发包里不要；符号文件仍留在 OutputDir 供本地分析。
        # 做法：先把「除 pdb 外」的文件搬进暂存目录，再用 Compress-Archive 压。
        # 不用 ZipFile/CreateEntryFromFile 手工写：Windows PowerShell 5.1 的 System.IO.Compression
        # 没有 EntryNameEncoding 属性（.NET Framework 4.x），条目名按系统 ANSI 码页写 → 中文名乱码；
        # Compress-Archive 的条目名编码是对的。
        $stage = Join-Path (Split-Path $OutputDir -Parent) '.stage-aot'
        if (Test-Path $stage) {
            Remove-Item $stage -Recurse -Force
        }
        New-Item -ItemType Directory -Force -Path $stage | Out-Null
        try {
            $root = (Resolve-Path $OutputDir).Path.TrimEnd('\', '/')
            Get-ChildItem -Path $OutputDir -Recurse -File | Where-Object { $_.Extension -ne '.pdb' } | ForEach-Object {
                $relative = $_.FullName.Substring($root.Length).TrimStart('\', '/')
                $target = Join-Path $stage $relative
                $targetDir = Split-Path $target -Parent
                if (-not (Test-Path $targetDir)) {
                    New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
                }
                Copy-Item $_.FullName -Destination $target -Force
            }
            Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -Force
        }
        finally {
            Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    else {
        Compress-Archive -Path (Join-Path $OutputDir '*') -DestinationPath $zipPath -Force
    }

    $fixed = ConvertTo-ZipForwardSlash -ZipPath $zipPath
    if ($fixed -gt 0) {
        Write-Host ("zip 条目名分隔符已统一成正斜杠（改了 {0} 处）" -f $fixed)
    }

    $size = (Get-Item $zipPath).Length
    Write-Host ("打包完成：{0}（{1:N0} 字节）" -f $zipPath, $size)
}
