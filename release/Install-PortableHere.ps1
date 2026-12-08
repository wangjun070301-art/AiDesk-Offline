[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$TargetBaseDir,
    [switch]$NonInteractive
)

$ErrorActionPreference = 'Stop'
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch { }

$releaseRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$sourceDir = Join-Path $releaseRoot 'AiDesk-MinerU-Compact'

if (-not (Test-Path -LiteralPath (Join-Path $sourceDir 'AiDesk.exe') -PathType Leaf)) {
    throw "未找到便携版源程序：$sourceDir\AiDesk.exe"
}
$modelRel = 'models\qwen3-4b-instruct-2507-q4_k_m.gguf'
$srcModel = Join-Path $sourceDir $modelRel
if (-not (Test-Path -LiteralPath $srcModel -PathType Leaf)) {
    throw "未找到核心模型文件：$srcModel"
}

if ([string]::IsNullOrWhiteSpace($TargetBaseDir) -and -not [string]::IsNullOrWhiteSpace($env:AIDESK_TARGET_DIR)) {
    $TargetBaseDir = $env:AIDESK_TARGET_DIR
}
if ([string]::IsNullOrWhiteSpace($TargetBaseDir)) {
    $TargetBaseDir = (Get-Location).Path
}
$TargetBaseDir = $TargetBaseDir.Trim().Trim('"', "'").TrimEnd('\')
if ($TargetBaseDir -match '^[A-Za-z]:$') {
    $TargetBaseDir = $TargetBaseDir + '\'
}

# 防止误在源发布目录内覆盖自身
$normRelease = ([IO.Path]::GetFullPath($releaseRoot)).TrimEnd('\').ToLowerInvariant()
$normTarget = ([IO.Path]::GetFullPath($TargetBaseDir)).TrimEnd('\').ToLowerInvariant()
if ($normTarget -eq $normRelease -or $normTarget.StartsWith($normRelease + '\')) {
    if ($NonInteractive) {
        throw "目标目录不能位于源发布目录内：$TargetBaseDir"
    }
    Write-Host ''
    Write-Host '======================================================' -ForegroundColor Yellow
    Write-Host '  提示：检测到你在项目源目录直接双击了安装脚本！      ' -ForegroundColor Yellow
    Write-Host '======================================================' -ForegroundColor Yellow
    Write-Host '正确用法：把「一键安装到当前目录.cmd」复制到你的 U 盘文件夹' -ForegroundColor Cyan
    Write-Host '          （例如 E:\本地部署\）后再双击，就会装到那个文件夹里。' -ForegroundColor Cyan
    $custom = Read-Host "`n也可以现在直接输入目标文件夹路径（例如 E:\本地部署，直接回车退出）"
    if ([string]::IsNullOrWhiteSpace($custom)) {
        exit 0
    }
    $TargetBaseDir = $custom.Trim().TrimEnd('\')
    if ($TargetBaseDir -match '^[A-Za-z]:$') { $TargetBaseDir += '\' }
}

if (-not (Test-Path -LiteralPath $TargetBaseDir)) {
    New-Item -ItemType Directory -Force -Path $TargetBaseDir | Out-Null
}
$resolvedBase = (Resolve-Path -LiteralPath $TargetBaseDir).Path
$appDestDir = Join-Path $resolvedBase 'AiDesk'
$launcherPath = Join-Path $resolvedBase '启动AiDesk.cmd'

$targetRoot = [IO.Path]::GetPathRoot($resolvedBase)
$driveInfo = [IO.DriveInfo]::new($targetRoot)
$fsType = $driveInfo.DriveFormat
$freeGB = $driveInfo.AvailableFreeSpace / 1GB
$isUpdate = Test-Path -LiteralPath (Join-Path $appDestDir $modelRel) -PathType Leaf

Write-Host ''
Write-Host '======================================================' -ForegroundColor Cyan
Write-Host '      AiDesk 离线助手 - 当前目录极速直装（免解压）     ' -ForegroundColor Cyan
Write-Host '======================================================' -ForegroundColor Cyan
Write-Host ("  安装来源：{0}" -f $sourceDir)
Write-Host ("  安装目录：{0}" -f $appDestDir) -ForegroundColor Green
Write-Host ("  启动入口：{0}" -f $launcherPath) -ForegroundColor Green
Write-Host ("  目标磁盘：{0} ({1})  当前可用：{2:N2} GB" -f $targetRoot, $fsType, $freeGB)
if ($isUpdate) {
    Write-Host '  安装模式：极速增量更新（仅同步改动文件，保留个人对话与数据）' -ForegroundColor Yellow
} else {
    Write-Host '  安装模式：全新便携直装（免解压，装完即用，自动剔除冗余缓存）' -ForegroundColor Yellow
    if ($driveInfo.AvailableFreeSpace -lt 8900000000L) {
        throw ("目标磁盘可用空间不足！全新直装需要约 8.3 GB，当前剩余 {0:N2} GB。" -f $freeGB)
    }
    if ($fsType -eq 'FAT32') {
        Write-Host '  [提速提示] 当前 U 盘为 FAT32，小文件写入较慢；已启用 16 线程直写与精简模式。' -ForegroundColor DarkYellow
    }
}

function Invoke-RobocopyWithLiveProgress {
    param(
        [string]$StageTitle,
        [string]$Src,
        [string]$Dst,
        [string[]]$ExtraArgs
    )
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $argsList = @(
        "`"$Src`"",
        "`"$Dst`""
    ) + $ExtraArgs + @('/BYTES', '/NDL', '/NJH', '/NJS', '/NP', '/NC', '/R:1', '/W:1')

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'robocopy.exe'
    $psi.Arguments = ($argsList -join ' ')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    [void]$proc.Start()

    $copiedFiles = 0
    $copiedBytes = [long]0
    $lastReportMs = -1000L

    Write-Host ("`n{0}" -f $StageTitle) -ForegroundColor Cyan
    Write-Host '  正在扫描并同步...' -NoNewline

    while (-not $proc.StandardOutput.EndOfStream) {
        $line = $proc.StandardOutput.ReadLine()
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $trimmed = $line.Trim()
        if ($trimmed -match '^\*EXTRA') { continue }
        if ($trimmed -match '^(\d+)\s+\S') {
            $copiedFiles++
            $copiedBytes += [long]$Matches[1]
        } else {
            continue
        }

        if (($sw.ElapsedMilliseconds - $lastReportMs) -ge 350) {
            $sec = [math]::Max(0.1, $sw.Elapsed.TotalSeconds)
            $mb = $copiedBytes / 1MB
            $speed = $mb / $sec
            $elapsedStr = $sw.Elapsed.ToString('mm\:ss')
            Write-Host ("`r  已同步 {0} 个文件 | 约 {1:N1} MB | 速率 {2:N1} MB/s | 耗时 {3}   " -f $copiedFiles, $mb, $speed, $elapsedStr) -NoNewline
            $lastReportMs = $sw.ElapsedMilliseconds
        }
    }

    $proc.WaitForExit()
    $sw.Stop()
    $code = $proc.ExitCode
    if ($code -ge 8) {
        $errText = $proc.StandardError.ReadToEnd()
        Write-Host ''
        throw "Robocopy 同步失败（退出码 $code）：$errText"
    }
    $sec = [math]::Max(0.01, $sw.Elapsed.TotalSeconds)
    $mb = $copiedBytes / 1MB
    $speed = $mb / $sec
    $elapsedStr = $sw.Elapsed.ToString('mm\:ss\.f')
    if ($copiedFiles -eq 0) {
        Write-Host ("`r  全部已是最新，无需重复写入（耗时 {0}）                               " -f $elapsedStr) -ForegroundColor Green
    } else {
        Write-Host ("`r  完成：同步 {0} 个文件（约 {1:N1} MB，均速 {2:N1} MB/s，耗时 {3}）        " -f $copiedFiles, $mb, $speed, $elapsedStr) -ForegroundColor Green
    }
    return [pscustomobject]@{ Files = $copiedFiles; Bytes = $copiedBytes; Seconds = $sw.Elapsed.TotalSeconds }
}

$totalSw = [Diagnostics.Stopwatch]::StartNew()

# 自动关闭正在从目标目录运行的 AiDesk / llama-server / python 进程，避免文件被占用导致同步失败
$normAppDest = ([IO.Path]::GetFullPath($appDestDir)).TrimEnd('\').ToLowerInvariant() + '\'
$lockingProcs = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
    $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant().StartsWith($normAppDest)
})
if ($lockingProcs.Count -gt 0) {
    Write-Host ("`n检测到目标目录有 {0} 个运行中进程占用文件，正在自动关闭..." -f $lockingProcs.Count) -ForegroundColor Yellow
    foreach ($lp in $lockingProcs) {
        Stop-Process -Id $lp.ProcessId -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Milliseconds 800
}

# 确保目标主目录与模型目录存在
New-Item -ItemType Directory -Force -Path $appDestDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $appDestDir 'models') | Out-Null

# 阶段 1：大体积模型文件无缓冲直写 (/J + /MT:4 + /FFT)
$r1 = Invoke-RobocopyWithLiveProgress `
    -StageTitle '[1/2] 同步核心模型与 OCR 模型（大文件无缓冲直写模式）' `
    -Src (Join-Path $sourceDir 'models') `
    -Dst (Join-Path $appDestDir 'models') `
    -ExtraArgs @('/MIR', '/J', '/MT:4', '/FFT', '/XD', '__pycache__')

# 阶段 2：主程序与 Python/Office 运行时 16 线程增量镜像（仅按精确根路径排除顶层 models/data/logs/run，绝不误伤 runtime 内部同名目录）
$xdModels = '"' + (Join-Path $sourceDir 'models') + '"'
$xdData = '"' + (Join-Path $sourceDir 'data') + '"'
$xdLogs = '"' + (Join-Path $sourceDir 'logs') + '"'
$xdRun = '"' + (Join-Path $sourceDir 'run') + '"'
$r2 = Invoke-RobocopyWithLiveProgress `
    -StageTitle '[2/2] 同步主程序与 Office/OCR 运行时（16 线程并发，自动剔除缓存）' `
    -Src $sourceDir `
    -Dst $appDestDir `
    -ExtraArgs @('/MIR', '/MT:16', '/FFT', '/XD', $xdModels, $xdData, $xdLogs, $xdRun, '__pycache__', '/XF', '*.pyc', '*.pyo')

# 确保空的运行目录存在（不覆盖已有用户对话数据）
foreach ($sub in @('data', 'data\sessions', 'logs', 'run')) {
    $p = Join-Path $appDestDir $sub
    if (-not (Test-Path -LiteralPath $p)) {
        New-Item -ItemType Directory -Force -Path $p | Out-Null
    }
}

# 生成纯 ASCII + CRLF 的防卡顿 U 盘直跑启动器
$launcherLines = @(
    '@echo off',
    'setlocal',
    'title AiDesk Offline Assistant',
    'set "PYTHONDONTWRITEBYTECODE=1"',
    'set "AIDESK_TMP=%TEMP%\AiDeskRuntime"',
    'if not exist "%AIDESK_TMP%" mkdir "%AIDESK_TMP%" >nul 2>&1',
    'set "TEMP=%AIDESK_TMP%"',
    'set "TMP=%AIDESK_TMP%"',
    'cd /d "%~dp0AiDesk"',
    'if not exist "AiDesk.exe" (',
    '  echo [ERROR] AiDesk\AiDesk.exe not found!',
    '  pause',
    '  exit /b 1',
    ')',
    'start "" "AiDesk.exe"'
)
$ascii = [System.Text.Encoding]::ASCII
[IO.File]::WriteAllText($launcherPath, ($launcherLines -join "`r`n") + "`r`n", $ascii)

# 关键核心文件与运行时目录完整性核验
$criticalChecks = @(
    'AiDesk.exe',
    'config.json',
    $modelRel,
    'runtime\llama\llama-server.exe',
    'runtime\mineru\offline_bootstrap.py'
)
foreach ($rel in $criticalChecks) {
    $sLen = (Get-Item -LiteralPath (Join-Path $sourceDir $rel)).Length
    $dPath = Join-Path $appDestDir $rel
    if (-not (Test-Path -LiteralPath $dPath -PathType Leaf)) {
        throw "核验失败：缺少关键文件 $rel"
    }
    $dLen = (Get-Item -LiteralPath $dPath).Length
    if ($sLen -ne $dLen) {
        throw "核验失败：$rel 大小不一致（源 $sLen 字节 vs 目标 $dLen 字节）"
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $appDestDir 'runtime\mineru\models') -PathType Container)) {
    throw "核验失败：缺少离线识别模型目录 runtime\mineru\models"
}

$totalSw.Stop()
$totalFiles = $r1.Files + $r2.Files
Write-Host ''
Write-Host '======================================================' -ForegroundColor Green
Write-Host ("  安装完成！总耗时：{0}（本次同步 {1} 个文件）" -f $totalSw.Elapsed.ToString('mm\:ss\.f'), $totalFiles) -ForegroundColor Green
Write-Host ("  程序目录：{0}" -f $appDestDir) -ForegroundColor Green
Write-Host ("  直接双击：{0} 即可立即使用（无需解压）！" -f $launcherPath) -ForegroundColor Green
Write-Host '======================================================' -ForegroundColor Green
