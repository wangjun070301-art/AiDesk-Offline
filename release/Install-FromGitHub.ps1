[CmdletBinding()]
param(
    [string]$TargetBaseDir,
    [string]$Repo = 'wangjun070301-art/AiDesk-Offline',
    [string]$ReleaseTag = 'v1.0.0',
    [switch]$KeepDownloadCache,
    [switch]$NonInteractive
)

$ErrorActionPreference = 'Stop'
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch { }

if ([string]::IsNullOrWhiteSpace($TargetBaseDir) -and -not [string]::IsNullOrWhiteSpace($env:AIDESK_TARGET_DIR)) {
    $TargetBaseDir = $env:AIDESK_TARGET_DIR
}
if ([string]::IsNullOrWhiteSpace($TargetBaseDir)) {
    $TargetBaseDir = (Get-Location).Path
}
$TargetBaseDir = $TargetBaseDir.Trim().Trim('"', "'").TrimEnd('\')
if ($TargetBaseDir -match '^[A-Za-z]:$') {
    $TargetBaseDir += '\'
}
if (-not (Test-Path -LiteralPath $TargetBaseDir)) {
    New-Item -ItemType Directory -Force -Path $TargetBaseDir | Out-Null
}
$resolvedBase = (Resolve-Path -LiteralPath $TargetBaseDir).Path
$appDestDir = Join-Path $resolvedBase 'AiDesk'
$launcherPath = Join-Path $resolvedBase '启动AiDesk.cmd'
$dlCacheDir = Join-Path $resolvedBase '.aidesk-download-cache'

$targetRoot = [IO.Path]::GetPathRoot($resolvedBase)
$driveInfo = [IO.DriveInfo]::new($targetRoot)
$freeGB = $driveInfo.AvailableFreeSpace / 1GB

Write-Host ''
Write-Host '======================================================' -ForegroundColor Cyan
Write-Host '     AiDesk 离线助手 - GitHub 一键联网下载并部署       ' -ForegroundColor Cyan
Write-Host '======================================================' -ForegroundColor Cyan
Write-Host ("  目标目录：{0}" -f $appDestDir) -ForegroundColor Green
Write-Host ("  启动入口：{0}" -f $launcherPath) -ForegroundColor Green
Write-Host ("  目标磁盘：{0} ({1})  当前可用：{2:N2} GB" -f $targetRoot, $driveInfo.DriveFormat, $freeGB)

if ($driveInfo.AvailableFreeSpace -lt 14500000000L) {
    Write-Host ("  [空间提醒] 下载缓存+解压过程峰值需要约 14 GB 空间（解压完成后会自动清理约 5.5 GB 缓存），当前剩余 {0:N2} GB。" -f $freeGB) -ForegroundColor Yellow
}

$directBase = "https://github.com/$Repo/releases/download/$ReleaseTag"
$mirrorPrefixes = @(
    '',
    'https://gh-proxy.com/',
    'https://ghfast.top/'
)

function Select-BestRoute {
    param([string]$TestUrl)
    Write-Host "`n[1/4] 正在自动探测最快的 GitHub 下载线路..." -ForegroundColor Cyan
    foreach ($prefix in $mirrorPrefixes) {
        $url = if ($prefix) { "$prefix$TestUrl" } else { $TestUrl }
        $label = if ($prefix) { $prefix.TrimEnd('/') } else { 'GitHub 直连' }
        try {
            $resp = & curl.exe -fsSL --connect-timeout 8 --max-time 15 "$url" 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($resp)) {
                $parsed = $resp | ConvertFrom-Json
                if ($parsed.parts -and $parsed.parts.Count -gt 0) {
                    Write-Host ("  已选择线路：{0}（连接正常）" -f $label) -ForegroundColor Green
                    return [pscustomobject]@{ Prefix = $prefix; Label = $label; Manifest = $parsed }
                }
            }
        } catch { }
        Write-Host ("  线路不可用，尝试下一条：{0}" -f $label) -ForegroundColor DarkGray
    }
    throw "无法连接到 GitHub Release（$TestUrl），请检查网络连接后重试。"
}

function Download-WithResume {
    param(
        [string]$FileName,
        [long]$ExpectedSize,
        [string]$ExpectedSha256,
        [string]$DestPath,
        [string]$PreferredPrefix
    )
    if (Test-Path -LiteralPath $DestPath -PathType Leaf) {
        $existing = Get-Item -LiteralPath $DestPath
        if ($existing.Length -eq $ExpectedSize) {
            Write-Host ("  [核验已缓存] {0} ..." -f $FileName) -NoNewline
            $h = (Get-FileHash -LiteralPath $DestPath -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($h -eq $ExpectedSha256.ToLowerInvariant()) {
                Write-Host ' 校验一致（跳过下载）' -ForegroundColor Green
                return
            }
            Write-Host ' 校验不一致，重新下载' -ForegroundColor Yellow
            Remove-Item -LiteralPath $DestPath -Force
        } elseif ($existing.Length -gt $ExpectedSize) {
            Remove-Item -LiteralPath $DestPath -Force
        }
    }

    $orderedPrefixes = @($PreferredPrefix) + @($mirrorPrefixes | Where-Object { $_ -ne $PreferredPrefix })
    $rawUrl = "$directBase/$FileName"
    $downloaded = $false
    foreach ($prefix in $orderedPrefixes) {
        $url = if ($prefix) { "$prefix$rawUrl" } else { $rawUrl }
        $label = if ($prefix) { $prefix.TrimEnd('/') } else { 'GitHub 直连' }
        Write-Host ("  正在下载 {0} ({1:N1} MB) [{2}]（支持断点续传）..." -f $FileName, ($ExpectedSize / 1MB), $label) -ForegroundColor Yellow
        & curl.exe -L -f -C - --retry 5 --retry-delay 2 --connect-timeout 15 --progress-bar -o "$DestPath" "$url"
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $DestPath -PathType Leaf)) {
            $curLen = (Get-Item -LiteralPath $DestPath).Length
            if ($curLen -eq $ExpectedSize) {
                Write-Host ("  校验 {0} SHA-256 ..." -f $FileName) -NoNewline
                $h = (Get-FileHash -LiteralPath $DestPath -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($h -eq $ExpectedSha256.ToLowerInvariant()) {
                    Write-Host ' 通过' -ForegroundColor Green
                    $downloaded = $true
                    break
                } else {
                    Write-Host ' 哈希不匹配，删除重试' -ForegroundColor Red
                    Remove-Item -LiteralPath $DestPath -Force -ErrorAction SilentlyContinue
                }
            }
        }
        Write-Host ("  当前线路中断，切换备用线路继续..." ) -ForegroundColor DarkYellow
    }
    if (-not $downloaded) {
        throw "下载或校验失败：$FileName（再次双击脚本会自动断点续传）"
    }
}

$manifestUrl = "$directBase/github-release-manifest.json"
$route = Select-BestRoute -TestUrl $manifestUrl
$manifest = $route.Manifest

New-Item -ItemType Directory -Force -Path $dlCacheDir | Out-Null

# 自动关闭目标目录内正在运行的旧进程
if (Test-Path -LiteralPath $appDestDir) {
    $normAppDest = ([IO.Path]::GetFullPath($appDestDir)).TrimEnd('\').ToLowerInvariant() + '\'
    $lockingProcs = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant().StartsWith($normAppDest)
    })
    if ($lockingProcs.Count -gt 0) {
        Write-Host ("`n检测到目标目录有 {0} 个旧进程正在运行，正在自动关闭..." -f $lockingProcs.Count) -ForegroundColor Yellow
        foreach ($lp in $lockingProcs) { Stop-Process -Id $lp.ProcessId -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Milliseconds 800
    }
}

Write-Host ("`n[2/4] 下载便携包分卷（共 {0} 个分卷，总大小约 {1:N2} GB）" -f $manifest.parts.Count, ($manifest.total_size / 1GB)) -ForegroundColor Cyan
$sevenZipPath = Join-Path $dlCacheDir $manifest.extractor.name
Download-WithResume -FileName $manifest.extractor.name -ExpectedSize ([long]$manifest.extractor.size) -ExpectedSha256 $manifest.extractor.sha256 -DestPath $sevenZipPath -PreferredPrefix $route.Prefix

foreach ($part in $manifest.parts) {
    $partPath = Join-Path $dlCacheDir $part.name
    Download-WithResume -FileName $part.name -ExpectedSize ([long]$part.size) -ExpectedSha256 $part.sha256 -DestPath $partPath -PreferredPrefix $route.Prefix
}

Write-Host "`n[3/4] 正在解压到当前目录（AiDesk\）..." -ForegroundColor Cyan
$firstPart = Join-Path $dlCacheDir $manifest.parts[0].name
& $sevenZipPath x "$firstPart" "-o$resolvedBase" -y -mmt=on | Select-Object -Last 8
if ($LASTEXITCODE -ne 0) {
    throw "解压失败（7za 退出码 $LASTEXITCODE），请检查磁盘剩余空间。"
}

# 自动拉取 GitHub 最新 Release 的 AiDesk.exe 主程序热更新（确保新电脑/新U盘装完即为最新版！）
Write-Host "`n[3.5/4] 正在同步 GitHub 最新版主程序 (AiDesk.exe)..." -ForegroundColor Cyan
try {
    $latestExeUrl = "https://github.com/$Repo/releases/latest/download/AiDesk.exe"
    $orderedPrefixes = @($route.Prefix) + @($mirrorPrefixes | Where-Object { $_ -ne $route.Prefix })
    $tmpLatestExe = Join-Path $dlCacheDir 'AiDesk-latest.exe'
    $syncedLatest = $false
    foreach ($prefix in $orderedPrefixes) {
        $u = if ($prefix) { "$prefix$latestExeUrl" } else { $latestExeUrl }
        & curl.exe -fsSL --connect-timeout 10 --max-time 30 -o "$tmpLatestExe" "$u" 2>$null
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $tmpLatestExe -PathType Leaf)) {
            $fi = Get-Item -LiteralPath $tmpLatestExe
            $head = [IO.File]::ReadAllBytes($tmpLatestExe)[0..1]
            if ($fi.Length -gt 50000 -and $head[0] -eq 0x4D -and $head[1] -eq 0x5A) {
                Copy-Item -LiteralPath $tmpLatestExe -Destination (Join-Path $appDestDir 'AiDesk.exe') -Force
                Write-Host ("  已自动更新至 GitHub 最新版 AiDesk.exe ({0:N1} KB)" -f ($fi.Length / 1KB)) -ForegroundColor Green
                $syncedLatest = $true
                break
            }
        }
    }
    if (-not $syncedLatest) {
        Write-Host '  [提示] 暂未获取到最新增量主程序，已保留基础包内程序（启动后可在软件内点击「更新」升级）。' -ForegroundColor DarkYellow
    }
} catch {
    Write-Host '  [提示] 跳过最新增量主程序检查，已保留基础包内程序。' -ForegroundColor DarkYellow
}

Write-Host "`n[4/4] 生成免解压启动器并核验完整性..." -ForegroundColor Cyan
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

foreach ($rel in @('AiDesk.exe', 'config.json', 'models\qwen3-4b-instruct-2507-q4_k_m.gguf', 'runtime\llama\llama-server.exe', 'runtime\mineru\offline_bootstrap.py')) {
    $p = Join-Path $appDestDir $rel
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
        throw "部署核验失败：缺少关键文件 $rel"
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $appDestDir 'runtime\mineru\models') -PathType Container)) {
    throw '部署核验失败：缺少离线识别模型目录 runtime\mineru\models'
}

if (-not $KeepDownloadCache) {
    Write-Host '  正在清理临时下载分卷缓存，释放磁盘空间...' -ForegroundColor DarkGray
    Remove-Item -LiteralPath $dlCacheDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host '======================================================' -ForegroundColor Green
Write-Host '  全部下载并部署完成！无需其他操作，立即可离线使用！  ' -ForegroundColor Green
Write-Host ("  程序目录：{0}" -f $appDestDir) -ForegroundColor Green
Write-Host ("  启动入口：{0}" -f $launcherPath) -ForegroundColor Green
Write-Host '======================================================' -ForegroundColor Green
