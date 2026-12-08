[CmdletBinding()]
param(
    [string]$TargetDir,
    [switch]$ForceOverwrite
)

$ErrorActionPreference = 'Stop'
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch { }

$releaseRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$manifestPath = Join-Path $releaseRoot 'deployment-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "缺少清单文件：$manifestPath"
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$fat32Limit = 4294967295L

$filesToCopy = @(
    '一键部署离线助手.cmd',
    'Deploy-AiDesk.ps1',
    'deployment-manifest.json',
    'AiDesk-Base.7z.001',
    'AiDesk-Base.7z.002',
    'aidesk-update.zip',
    '7za.exe'
)

function Copy-FileWithProgress {
    param(
        [string]$SourcePath,
        [string]$DestPath,
        [string]$DisplayPrefix
    )
    $bufferSize = 8 * 1024 * 1024
    $buffer = New-Object byte[] $bufferSize
    $inStream = [IO.File]::OpenRead($SourcePath)
    $outStream = [IO.File]::Create($DestPath)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $total = $inStream.Length
    $copied = [long]0
    $lastReportMs = -1000L
    try {
        while (($read = $inStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $outStream.Write($buffer, 0, $read)
            $copied += $read
            if ($total -gt 10485760L -and ($sw.ElapsedMilliseconds - $lastReportMs) -ge 400) {
                $pct = [math]::Min(100, [math]::Floor(($copied * 100.0) / $total))
                $mbDone = $copied / 1MB
                $mbTotal = $total / 1MB
                $sec = [math]::Max(0.1, $sw.Elapsed.TotalSeconds)
                $speed = $mbDone / $sec
                Write-Host ("`r{0} {1,3}% ({2:N0}/{3:N0} MB, {4:N1} MB/s)   " -f $DisplayPrefix, $pct, $mbDone, $mbTotal, $speed) -NoNewline
                $lastReportMs = $sw.ElapsedMilliseconds
            }
        }
        $outStream.Flush()
    } finally {
        $outStream.Dispose()
        $inStream.Dispose()
    }
    if ($total -gt 10485760L) {
        $sec = [math]::Max(0.1, $sw.Elapsed.TotalSeconds)
        $speed = ($total / 1MB) / $sec
        Write-Host ("`r{0} 100% ({1:N0} MB, {2:N1} MB/s) 校验中...   " -f $DisplayPrefix, ($total / 1MB), $speed) -NoNewline
    }
}

Write-Host ''
Write-Host '==================================================' -ForegroundColor Cyan
Write-Host '         AiDesk 离线助手 - 一键安装到 U 盘         ' -ForegroundColor Cyan
Write-Host '==================================================' -ForegroundColor Cyan

# 1. 快速检查本地 7 个发布文件是否存在且符合 FAT32 限制
$sourceInfo = @()
$totalBytes = [long]0
foreach ($name in $filesToCopy) {
    $src = Join-Path $releaseRoot $name
    if (-not (Test-Path -LiteralPath $src -PathType Leaf)) {
        throw "缺少必要发布文件：$src"
    }
    $item = Get-Item -LiteralPath $src
    if ($item.Length -gt $fat32Limit) {
        throw "文件超过 FAT32 单文件 4 GiB 限制：$name"
    }
    $expectedHash = $null
    if ($name -eq $manifest.patch.file) {
        $expectedHash = $manifest.patch.sha256
    } else {
        foreach ($p in $manifest.parts) {
            if ($p.name -eq $name) {
                $expectedHash = $p.sha256
                if ($item.Length -ne $p.size) {
                    throw "分卷大小与清单不一致：$name"
                }
            }
        }
    }
    $totalBytes += $item.Length
    $sourceInfo += [pscustomobject]@{
        Name = $name
        Path = $src
        Length = $item.Length
        ExpectedHash = $expectedHash
    }
}
Write-Host ("已就绪：共 {0} 个离线交付文件，总大小约 {1:N2} GB（全部小于 4 GB，兼容 FAT32）" -f $sourceInfo.Count, ($totalBytes / 1GB)) -ForegroundColor Green

# 2. 检测本机 U 盘与移动硬盘
if ([string]::IsNullOrWhiteSpace($TargetDir)) {
    Write-Host "`n== 第 1 步：检测本机 U 盘 / 移动硬盘 ==" -ForegroundColor Cyan
    $usbDrives = @(Get-CimInstance Win32_LogicalDisk -Filter "DriveType = 2" -ErrorAction SilentlyContinue)
    $usbFixedLetters = @()
    try {
        $usbDisks = @(Get-Disk -ErrorAction SilentlyContinue | Where-Object { $_.BusType -eq 'USB' })
        foreach ($dk in $usbDisks) {
            $parts = @(Get-Partition -DiskNumber $dk.Number -ErrorAction SilentlyContinue | Where-Object { $_.DriveLetter })
            foreach ($pt in $parts) {
                $id = "$($pt.DriveLetter):"
                if (-not ($usbDrives | Where-Object { $_.DeviceID -eq $id })) {
                    $ld = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID = '$id'" -ErrorAction SilentlyContinue
                    if ($ld) { $usbFixedLetters += $ld }
                }
            }
        }
    } catch { }
    $allUsb = @($usbDrives) + @($usbFixedLetters)

    if ($allUsb.Count -gt 0) {
        foreach ($d in $allUsb) {
            $freeGB = [math]::Round(($d.FreeSpace / 1GB), 2)
            $sizeGB = [math]::Round(($d.Size / 1GB), 2)
            $label = if ([string]::IsNullOrWhiteSpace($d.VolumeName)) { '无卷标' } else { $d.VolumeName }
            $tag = if ($d.DriveType -eq 2) { '可移动U盘' } else { 'USB移动硬盘' }
            Write-Host ("  [{0}] {1}\   名称: {2}   格式: {3}   可用: {4} GB / 共 {5} GB" -f $tag, $d.DeviceID, $label, $d.FileSystem, $freeGB, $sizeGB) -ForegroundColor Yellow
        }
    } else {
        Write-Host '  当前未检测到 U 盘或 USB 移动硬盘（可直接输入目标盘符或文件夹路径）。' -ForegroundColor DarkYellow
    }

    $defaultChoice = if ($allUsb.Count -eq 1) { $allUsb[0].DeviceID } else { '' }
    $prompt = if ($defaultChoice) { "`n请输入目标 U 盘盘符或路径（直接回车默认写入 $defaultChoice\，输入 Q 退出）" } else { "`n请输入目标 U 盘盘符或路径（例如 E 或 E:\AiDesk，输入 Q 退出）" }
    $inputStr = Read-Host $prompt
    if ($null -eq $inputStr) { $inputStr = '' }
    $inputStr = $inputStr.Trim()
    if ($inputStr -match '^[Qq]$') {
        Write-Host '已取消操作。' -ForegroundColor Yellow
        exit 0
    }
    if ([string]::IsNullOrWhiteSpace($inputStr) -and $defaultChoice) {
        $inputStr = $defaultChoice
    }
    if ([string]::IsNullOrWhiteSpace($inputStr)) {
        throw '未输入目标盘符或路径，已取消。'
    }
    if ($inputStr -match '^[A-Za-z]:?$') {
        $TargetDir = $inputStr.Substring(0, 1).ToUpperInvariant() + ':\'
    } else {
        $TargetDir = $inputStr
    }
}

if (-not (Test-Path -LiteralPath $TargetDir)) {
    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
}
$resolvedTarget = (Resolve-Path -LiteralPath $TargetDir).Path
$targetRoot = [IO.Path]::GetPathRoot($resolvedTarget)
$driveInfo = [IO.DriveInfo]::new($targetRoot)

# 3. 逐个复制与 SHA-256 校验（已存在且哈希一致自动跳过）
Write-Host ("`n== 第 2 步：写入到 {0} 并校验完整性 ==" -f $resolvedTarget) -ForegroundColor Cyan
$index = 0
foreach ($f in $sourceInfo) {
    $index++
    $dst = Join-Path $resolvedTarget $f.Name
    $prefix = ("[{0}/{1}] {2} ({3:N2} MB) ..." -f $index, $sourceInfo.Count, $f.Name, ($f.Length / 1MB))
    Write-Host ($prefix + ' ') -NoNewline

    $srcHash = if ($f.ExpectedHash) { $f.ExpectedHash.ToLowerInvariant() } else { (Get-FileHash -LiteralPath $f.Path -Algorithm SHA256).Hash.ToLowerInvariant() }

    if (-not $ForceOverwrite -and (Test-Path -LiteralPath $dst -PathType Leaf)) {
        $dstItem = Get-Item -LiteralPath $dst
        if ($dstItem.Length -eq $f.Length) {
            if ($f.Length -gt 10485760L) {
                Write-Host '正在校验已存在文件...' -NoNewline
            }
            $dstHash = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($dstHash -eq $srcHash) {
                Write-Host ("`r{0} 已存在且校验一致（跳过）               " -f $prefix) -ForegroundColor Green
                continue
            }
        }
    }

    if ($driveInfo.AvailableFreeSpace -lt ($f.Length + 52428800L)) {
        Write-Host '空间不足' -ForegroundColor Red
        throw ("目标磁盘可用空间不足！复制 {0} 需要约 {1:N2} GB，当前剩余 {2:N2} GB。" -f $f.Name, ($f.Length / 1GB), ($driveInfo.AvailableFreeSpace / 1GB))
    }

    Copy-FileWithProgress -SourcePath $f.Path -DestPath $dst -DisplayPrefix $prefix
    $verifyHash = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($verifyHash -ne $srcHash) {
        Write-Host ("`r{0} 校验失败                               " -f $prefix) -ForegroundColor Red
        throw "写入后校验失败，U 盘可能存在坏块或写入异常：$($f.Name)"
    }
    Write-Host ("`r{0} 写入并校验通过                         " -f $prefix) -ForegroundColor Green
}

Write-Host "`n==================================================" -ForegroundColor Green
Write-Host "  全部 7 个文件已安全写入：$resolvedTarget" -ForegroundColor Green
Write-Host '  插到其他 Windows 10/11 电脑后，双击 U 盘里的「一键部署离线助手.cmd」即可使用！' -ForegroundColor Green
Write-Host '==================================================' -ForegroundColor Green