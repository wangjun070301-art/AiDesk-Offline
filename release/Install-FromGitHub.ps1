[CmdletBinding()]
param(
    [string]$TargetBaseDir,
    [string]$Repo = 'wangjun070301-art/AiDesk-Offline',
    [string]$ReleaseTag = 'v1.0.0',
    [string]$ModelScopeRepo = 'makabakawangjun/AiDesk-Offline',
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

$targetRoot = [IO.Path]::GetPathRoot($resolvedBase)
$driveInfo = [IO.DriveInfo]::new($targetRoot)
$freeGB = $driveInfo.AvailableFreeSpace / 1GB

# U 盘自动借用本机高速 SSD %TEMP% 暂存 5.36 GB 下载分卷，避免在慢速 U 盘上多写一遍 5.36 GB
$dlCacheDir = Join-Path $resolvedBase '.aidesk-download-cache'
$usingLocalTempCache = $false
if ($driveInfo.DriveType -eq [IO.DriveType]::Removable) {
    try {
        $sysRoot = [IO.Path]::GetPathRoot($env:TEMP)
        $sysDrive = [IO.DriveInfo]::new($sysRoot)
        if ($sysDrive.AvailableFreeSpace -gt 7500000000L) {
            $dlCacheDir = Join-Path $env:TEMP 'AiDesk-Download-Cache'
            $usingLocalTempCache = $true
        }
    } catch { }
}

Write-Host ''
Write-Host '======================================================' -ForegroundColor Cyan
Write-Host '   AiDesk 离线助手 - 极速多线程一键联网部署 (v2.2)     ' -ForegroundColor Cyan
Write-Host '======================================================' -ForegroundColor Cyan
Write-Host ("  目标目录：{0}" -f $appDestDir) -ForegroundColor Green
Write-Host ("  启动入口：{0}" -f $launcherPath) -ForegroundColor Green
Write-Host ("  目标磁盘：{0} ({1})  当前可用：{2:N2} GB" -f $targetRoot, $driveInfo.DriveFormat, $freeGB)
if ($usingLocalTempCache) {
    Write-Host ("  加速缓存：已自动启用本机 SSD 暂存 ({0})，U 盘少写 5.36 GB！" -f $dlCacheDir) -ForegroundColor Yellow
}

# 嵌入式纯 .NET 16 线程 HTTP Range 分片并发下载器（零外部依赖，支持断点与实时 MB/s）
$fastDownloaderCs = @'
#pragma warning disable
using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

public static class FastRangeDownloader
{
    public static void InitTls()
    {
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls; } catch { }
        ServicePointManager.DefaultConnectionLimit = 64;
        ServicePointManager.Expect100Continue = false;
    }

    public static double ProbeSpeedMBps(string url, int probeBytes)
    {
        InitTls();
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.UserAgent = "AiDesk-FastDeploy/2.2";
            req.Timeout = 8000;
            req.ReadWriteTimeout = 8000;
            req.AddRange(0, probeBytes - 1);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long got = 0;
            byte[] buf = new byte[65536];
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            {
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    got += n;
                    if (sw.ElapsedMilliseconds > 6000) break;
                }
            }
            sw.Stop();
            if (got < 32768) return 0.0;
            return (got / 1048576.0) / Math.Max(0.05, sw.Elapsed.TotalSeconds);
        }
        catch
        {
            return 0.0;
        }
    }

    public static bool DownloadParallel(string url, string destPath, long expectedSize, int threads, string label)
    {
        InitTls();
        if (expectedSize <= 2 * 1024 * 1024 || threads <= 1)
        {
            return DownloadSingle(url, destPath, label);
        }

        // 先探测服务端是否支持 Range
        bool supportsRange = false;
        try
        {
            HttpWebRequest probe = (HttpWebRequest)WebRequest.Create(url);
            probe.Method = "GET";
            probe.UserAgent = "AiDesk-FastDeploy/2.2";
            probe.Timeout = 10000;
            probe.AddRange(0, 1023);
            using (HttpWebResponse r = (HttpWebResponse)probe.GetResponse())
            {
                supportsRange = (r.StatusCode == HttpStatusCode.PartialContent);
            }
        }
        catch
        {
            supportsRange = false;
        }

        if (!supportsRange)
        {
            return DownloadSingle(url, destPath, label);
        }

        string tempPath = destPath + ".part";
        using (FileStream fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            fs.SetLength(expectedSize);
        }

        long chunkSize = (expectedSize + threads - 1) / threads;
        long totalDownloaded = 0;
        int failed = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Task[] tasks = new Task[threads];
        for (int i = 0; i < threads; i++)
        {
            int idx = i;
            long start = idx * chunkSize;
            long end = Math.Min(expectedSize - 1, start + chunkSize - 1);
            if (start > end)
            {
                tasks[idx] = Task.Factory.StartNew(() => { });
                continue;
            }
            tasks[idx] = Task.Factory.StartNew(() =>
            {
                long cur = start;
                int retries = 0;
                while (cur <= end && Volatile.Read(ref failed) == 0)
                {
                    try
                    {
                        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                        req.Method = "GET";
                        req.UserAgent = "AiDesk-FastDeploy/2.2";
                        req.Timeout = 20000;
                        req.ReadWriteTimeout = 20000;
                        req.AddRange(cur, end);
                        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                        using (Stream net = resp.GetResponseStream())
                        using (FileStream fs = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 262144))
                        {
                            fs.Seek(cur, SeekOrigin.Begin);
                            byte[] buf = new byte[131072];
                            int n;
                            while ((n = net.Read(buf, 0, buf.Length)) > 0)
                            {
                                fs.Write(buf, 0, n);
                                cur += n;
                                Interlocked.Add(ref totalDownloaded, n);
                            }
                        }
                    }
                    catch
                    {
                        retries++;
                        if (retries > 4)
                        {
                            Interlocked.Exchange(ref failed, 1);
                            return;
                        }
                        Thread.Sleep(500 * retries);
                    }
                }
            }, TaskCreationOptions.LongRunning);
        }

        while (!Task.WaitAll(tasks, 400))
        {
            long done = Interlocked.Read(ref totalDownloaded);
            double pct = Math.Min(100.0, done * 100.0 / expectedSize);
            double mbDone = done / 1048576.0;
            double mbTot = expectedSize / 1048576.0;
            double speed = mbDone / Math.Max(0.1, sw.Elapsed.TotalSeconds);
            double etaSec = (speed > 0.05) ? ((mbTot - mbDone) / speed) : 0;
            string eta = TimeSpan.FromSeconds(Math.Min(86400, etaSec)).ToString(@"mm\:ss");
            Console.Write(string.Format("\r  {0} | {1,5:F1}% ({2:N1}/{3:N1} MB) | {4,5:F1} MB/s | 剩余 {5}   ", label, pct, mbDone, mbTot, speed, eta));
        }

        sw.Stop();
        if (Volatile.Read(ref failed) != 0)
        {
            Console.WriteLine();
            try { File.Delete(tempPath); } catch { }
            return false;
        }
        double avgSpeed = (expectedSize / 1048576.0) / Math.Max(0.1, sw.Elapsed.TotalSeconds);
        Console.WriteLine(string.Format("\r  {0} | 100.0% ({1:N1} MB) | 均速 {2:F1} MB/s | 耗时 {3}       ", label, expectedSize / 1048576.0, avgSpeed, sw.Elapsed.ToString(@"mm\:ss")));
        if (File.Exists(destPath)) File.Delete(destPath);
        File.Move(tempPath, destPath);
        return true;
    }

    private static bool DownloadSingle(string url, string destPath, string label)
    {
        try
        {
            using (WebClient wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "AiDesk-FastDeploy/2.2");
                wc.DownloadFile(url, destPath);
            }
            return File.Exists(destPath);
        }
        catch
        {
            return false;
        }
    }
}
'@
if (-not ('FastRangeDownloader' -as [type])) {
    Add-Type -TypeDefinition $fastDownloaderCs -Language CSharp
}

$directGitHubBase = "https://github.com/$Repo/releases/download/$ReleaseTag"
$candidateBases = @()
if (-not [string]::IsNullOrWhiteSpace($ModelScopeRepo)) {
    $candidateBases += [pscustomobject]@{ Name = "魔搭国内高速CDN ($ModelScopeRepo)"; Base = "https://www.modelscope.cn/models/$ModelScopeRepo/resolve/master" }
}
$candidateBases += [pscustomobject]@{ Name = 'GitHub 直连'; Base = $directGitHubBase }
$candidateBases += [pscustomobject]@{ Name = '镜像加速1 (gh-proxy.com)'; Base = "https://gh-proxy.com/$directGitHubBase" }
$candidateBases += [pscustomobject]@{ Name = '镜像加速2 (ghfast.top)'; Base = "https://ghfast.top/$directGitHubBase" }
$candidateBases += [pscustomobject]@{ Name = '镜像加速3 (ghproxy.net)'; Base = "https://ghproxy.net/$directGitHubBase" }

# 1. 拉取各候选线路校验清单并实测真实 MB/s 带宽竞速排序
Write-Host "`n[1/4] 正在实测各节点真实下载速度（512 KB 竞速）..." -ForegroundColor Cyan
$rankedRoutes = @()
foreach ($c in $candidateBases) {
    $mParsed = $null
    try {
        $resp = & curl.exe -fsSL --connect-timeout 8 --max-time 15 "$($c.Base)/github-release-manifest.json" 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($resp)) {
            $tmpM = $resp | ConvertFrom-Json
            if ($tmpM.parts -and $tmpM.parts.Count -gt 0) { $mParsed = $tmpM }
        }
    } catch { }
    if (-not $mParsed) {
        Write-Host ("  测速 {0,-32} : 不可达" -f $c.Name) -ForegroundColor DarkGray
        continue
    }
    $probeFile = $mParsed.parts[0].name
    $mbps = [FastRangeDownloader]::ProbeSpeedMBps("$($c.Base)/$probeFile", 524288)
    $rankedRoutes += [pscustomobject]@{ Name = $c.Name; Base = $c.Base; Speed = $mbps; Manifest = $mParsed }
    $color = if ($mbps -ge 5.0) { 'Green' } elseif ($mbps -gt 0) { 'Yellow' } else { 'DarkGray' }
    Write-Host ("  测速 {0,-32} : {1,6:F2} MB/s" -f $c.Name, $mbps) -ForegroundColor $color
}
if ($rankedRoutes.Count -eq 0) {
    throw "无法连接到任何下载节点，请检查网络连接。"
}
$rankedRoutes = @($rankedRoutes | Sort-Object -Property Speed -Descending)
$bestRoute = $rankedRoutes[0]
$manifest = $bestRoute.Manifest
Write-Host ("  >>> 已锁定最快线路：{0}（16 线程并发模式）" -f $bestRoute.Name) -ForegroundColor Green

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

function Download-FastVerified {
    param(
        [string]$FileName,
        [long]$ExpectedSize,
        [string]$ExpectedSha256,
        [string]$DestPath
    )
    if (Test-Path -LiteralPath $DestPath -PathType Leaf) {
        $existing = Get-Item -LiteralPath $DestPath
        if ($existing.Length -eq $ExpectedSize) {
            Write-Host ("  [核验已缓存] {0} ..." -f $FileName) -NoNewline
            $h = (Get-FileHash -LiteralPath $DestPath -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($h -eq $ExpectedSha256.ToLowerInvariant()) {
                Write-Host ' 校验一致（跳过）' -ForegroundColor Green
                return
            }
            Write-Host ' 校验不一致，重新下载' -ForegroundColor Yellow
            Remove-Item -LiteralPath $DestPath -Force
        }
    }

    $threads = if ($ExpectedSize -gt 104857600L) { 16 } else { 4 }
    foreach ($r in $rankedRoutes) {
        if ($r.Speed -le 0 -and ($rankedRoutes | Where-Object { $_.Speed -gt 0 }).Count -gt 0) { continue }
        # 按当前线路对应清单核对大小与 SHA-256，确保魔搭与 GitHub 兜底线路各自校验一致
        $rSize = $ExpectedSize
        $rHash = $ExpectedSha256
        if ($r.Manifest) {
            if ($FileName -eq $r.Manifest.extractor.name) {
                $rSize = [long]$r.Manifest.extractor.size
                $rHash = $r.Manifest.extractor.sha256
            } else {
                foreach ($mp in $r.Manifest.parts) {
                    if ($mp.name -eq $FileName) { $rSize = [long]$mp.size; $rHash = $mp.sha256; break }
                }
            }
        }
        $url = "$($r.Base)/$FileName"
        Write-Host ("  开始下载 {0} ({1:N1} MB) [{2}] ..." -f $FileName, ($rSize / 1MB), $r.Name) -ForegroundColor Yellow
        $ok = [FastRangeDownloader]::DownloadParallel($url, $DestPath, $rSize, $threads, $FileName)
        if (-not $ok) {
            & curl.exe -L -f -C - --retry 4 --connect-timeout 15 --progress-bar -o "$DestPath" "$url"
            $ok = ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $DestPath -PathType Leaf))
        }
        if ($ok -and (Get-Item -LiteralPath $DestPath).Length -eq $rSize) {
            Write-Host ("  校验 {0} SHA-256 ..." -f $FileName) -NoNewline
            $h = (Get-FileHash -LiteralPath $DestPath -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($h -eq $rHash.ToLowerInvariant()) {
                Write-Host ' 通过' -ForegroundColor Green
                return
            }
            Write-Host ' 哈希不匹配，切换下一线路' -ForegroundColor Red
            Remove-Item -LiteralPath $DestPath -Force -ErrorAction SilentlyContinue
        }
    }
    throw "所有线路下载或校验均失败：$FileName"
}

Write-Host ("`n[2/4] 16 线程极速下载分卷（共 {0} 卷，总计约 {1:N2} GB）" -f $manifest.parts.Count, ($manifest.total_size / 1GB)) -ForegroundColor Cyan
$sevenZipPath = Join-Path $dlCacheDir $manifest.extractor.name
Download-FastVerified -FileName $manifest.extractor.name -ExpectedSize ([long]$manifest.extractor.size) -ExpectedSha256 $manifest.extractor.sha256 -DestPath $sevenZipPath

foreach ($part in $manifest.parts) {
    $partPath = Join-Path $dlCacheDir $part.name
    Download-FastVerified -FileName $part.name -ExpectedSize ([long]$part.size) -ExpectedSha256 $part.sha256 -DestPath $partPath
}

Write-Host "`n[3/4] 正在极速解压到目标目录（AiDesk\）..." -ForegroundColor Cyan
$firstPart = Join-Path $dlCacheDir $manifest.parts[0].name
$useSsdStageExtract = $false
if ($driveInfo.DriveType -eq [IO.DriveType]::Removable) {
    try {
        $sysDrive2 = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($env:TEMP))
        if ($sysDrive2.AvailableFreeSpace -gt 10500000000L) {
            $useSsdStageExtract = $true
        }
    } catch { }
}

if ($useSsdStageExtract) {
    $ssdExtractDir = Join-Path $env:TEMP ('AiDesk-Extract-' + [Guid]::NewGuid().ToString('N').Substring(0, 6))
    New-Item -ItemType Directory -Force -Path $ssdExtractDir | Out-Null
    try {
        Write-Host '  [加速策略] 检测到目标是 U 盘：先在本机高速 SSD 解压（约 30 秒），再 16 线程并发直写 U 盘...' -ForegroundColor Yellow
        & $sevenZipPath x "$firstPart" "-o$ssdExtractDir" -y -mmt=on -bsp1 -bso0
        if ($LASTEXITCODE -ne 0) {
            throw "SSD 暂存解压失败（7za 退出码 $LASTEXITCODE）。"
        }
        Write-Host "`n  正在 16 线程并发写入 U 盘（大文件无缓冲直写）..." -ForegroundColor Cyan
        $extractedApp = Join-Path $ssdExtractDir 'AiDesk'
        $rcSw = [Diagnostics.Stopwatch]::StartNew()
        $rcPsi = New-Object System.Diagnostics.ProcessStartInfo
        $rcPsi.FileName = 'robocopy.exe'
        $rcPsi.Arguments = "`"$extractedApp`" `"$appDestDir`" /MIR /MT:16 /J /FFT /BYTES /NDL /NJH /NJS /NP /NC /R:1 /W:1"
        $rcPsi.UseShellExecute = $false
        $rcPsi.RedirectStandardOutput = $true
        $rcPsi.CreateNoWindow = $true
        $rcProc = [Diagnostics.Process]::Start($rcPsi)
        $rcFiles = 0; $rcBytes = [long]0; $lastMs = -1000L
        while (-not $rcProc.StandardOutput.EndOfStream) {
            $ln = $rcProc.StandardOutput.ReadLine()
            if ($ln -and $ln.Trim() -match '^(\d+)\s+\S') {
                $rcFiles++; $rcBytes += [long]$Matches[1]
                if (($rcSw.ElapsedMilliseconds - $lastMs) -ge 400) {
                    $mb = $rcBytes / 1MB
                    $spd = $mb / [math]::Max(0.1, $rcSw.Elapsed.TotalSeconds)
                    Write-Host ("`r  已写入 U 盘 {0} 个文件 | {1:N1} MB | {2:N1} MB/s | 耗时 {3}   " -f $rcFiles, $mb, $spd, $rcSw.Elapsed.ToString('mm\:ss')) -NoNewline
                    $lastMs = $rcSw.ElapsedMilliseconds
                }
            }
        }
        $rcProc.WaitForExit()
        $rcSw.Stop()
        Write-Host ("`r  U 盘写入完成：共 {0} 个文件 ({1:N1} MB，耗时 {2})               " -f $rcFiles, ($rcBytes / 1MB), $rcSw.Elapsed.ToString('mm\:ss')) -ForegroundColor Green
        if ($rcProc.ExitCode -ge 8) { throw "写入 U 盘失败（robocopy 退出码 $($rcProc.ExitCode)）" }
    } finally {
        Remove-Item -LiteralPath $ssdExtractDir -Recurse -Force -ErrorAction SilentlyContinue
    }
} else {
    & $sevenZipPath x "$firstPart" "-o$resolvedBase" -y -mmt=on -bsp1 -bso0
    if ($LASTEXITCODE -ne 0) {
        throw "解压失败（7za 退出码 $LASTEXITCODE），请检查磁盘剩余空间。"
    }
}

Write-Host "`n[3.5/4] 正在同步 GitHub 最新版主程序 (AiDesk.exe)..." -ForegroundColor Cyan
try {
    $latestExeUrl = "https://github.com/$Repo/releases/latest/download/AiDesk.exe"
    $tmpLatestExe = Join-Path $dlCacheDir 'AiDesk-latest.exe'
    $prefixes = @('', 'https://gh-proxy.com/', 'https://ghfast.top/')
    foreach ($prefix in $prefixes) {
        $u = if ($prefix) { "$prefix$latestExeUrl" } else { $latestExeUrl }
        & curl.exe -fsSL --connect-timeout 10 --max-time 30 -o "$tmpLatestExe" "$u" 2>$null
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $tmpLatestExe -PathType Leaf)) {
            $fi = Get-Item -LiteralPath $tmpLatestExe
            $head = [IO.File]::ReadAllBytes($tmpLatestExe)[0..1]
            if ($fi.Length -gt 50000 -and $head[0] -eq 0x4D -and $head[1] -eq 0x5A) {
                Copy-Item -LiteralPath $tmpLatestExe -Destination (Join-Path $appDestDir 'AiDesk.exe') -Force
                Write-Host ("  已自动更新至最新版 AiDesk.exe ({0:N1} KB)" -f ($fi.Length / 1KB)) -ForegroundColor Green
                break
            }
        }
    }
} catch { }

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
    Write-Host '  正在清理临时下载缓存，释放磁盘空间...' -ForegroundColor DarkGray
    Remove-Item -LiteralPath $dlCacheDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host '======================================================' -ForegroundColor Green
Write-Host '  极速下载并部署完成！无需其他操作，立即可离线使用！  ' -ForegroundColor Green
Write-Host ("  程序目录：{0}" -f $appDestDir) -ForegroundColor Green
Write-Host ("  启动入口：{0}" -f $launcherPath) -ForegroundColor Green
Write-Host '======================================================' -ForegroundColor Green
