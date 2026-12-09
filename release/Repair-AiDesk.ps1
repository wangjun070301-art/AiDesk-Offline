#requires -Version 5.1
param(
    [string]$TargetDir = ""
)

$ErrorActionPreference = "Continue"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Write-Step([string]$msg) { Write-Host ("`n" + $msg) -ForegroundColor Cyan }
function Write-Ok([string]$msg)   { Write-Host ("  [OK] " + $msg) -ForegroundColor Green }
function Write-Warn([string]$msg) { Write-Host ("  [!]  " + $msg) -ForegroundColor Yellow }
function Write-Err([string]$msg)  { Write-Host ("  [X]  " + $msg) -ForegroundColor Red }

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "   AiDesk 离线 AI 助手 - 全能一键体检与修复工具 (v1.0)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

# 1. 自动定位 AiDesk 程序目录（兼容放在 AiDesk\ 内或与 启动AiDesk.cmd 同级）
$baseDir = if ($TargetDir) { $TargetDir.TrimEnd('\', '/') } elseif ($env:AIDESK_REPAIR_DIR) { $env:AIDESK_REPAIR_DIR.TrimEnd('\', '/') } else { (Split-Path -Parent $MyInvocation.MyCommand.Path).TrimEnd('\', '/') }
$appDir = $null
if ((Test-Path (Join-Path $baseDir "AiDesk.exe")) -or (Test-Path (Join-Path $baseDir "runtime\llama\llama-server.exe"))) {
    $appDir = $baseDir
} elseif ((Test-Path (Join-Path $baseDir "AiDesk\AiDesk.exe")) -or (Test-Path (Join-Path $baseDir "AiDesk\runtime\llama\llama-server.exe"))) {
    $appDir = Join-Path $baseDir "AiDesk"
} else {
    $appDir = $baseDir
}

Write-Host ("检测目标目录: " + $appDir) -ForegroundColor Gray
$fixedCount = 0
$fatalErrors = New-Object System.Collections.Generic.List[string]

# [1/7] 清理属于当前目录的残留进程（绝不误杀系统其他进程）
Write-Step "[1/7] 清理残留进程与解锁 U 盘占用..."
try {
    $normRoot = ($appDir.TrimEnd('\') + "\").ToLowerInvariant()
    $procs = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant().StartsWith($normRoot)
    }
    $killed = 0
    foreach ($p in $procs) {
        if ($p.ProcessId -ne $PID) {
            try {
                Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
                $killed++
            } catch {}
        }
    }
    if ($killed -gt 0) {
        Start-Sleep -Milliseconds 600
        Write-Ok ("已清理 " + $killed + " 个残留进程，文件与 U 盘已解锁")
        $fixedCount++
    } else {
        Write-Ok "未发现残留占用进程"
    }
} catch {
    Write-Warn ("进程检查跳过: " + $_.Exception.Message)
}

# [2/7] 清理陈旧 GPU 缓存、PID 锁、残缺临时文件与损坏的草稿模型
Write-Step "[2/7] 清理陈旧硬件缓存与残缺临时文件（保留聊天记录与知识库）..."
$cleanTargets = @(
    (Join-Path $appDir "run\gpu-devices.cache"),
    (Join-Path $appDir "run\server.pid"),
    (Join-Path $appDir "models\draft.gguf.downloading")
)
foreach ($f in $cleanTargets) {
    if (Test-Path $f) {
        Remove-Item -Force $f -ErrorAction SilentlyContinue
        Write-Ok ("已重置: " + (Split-Path -Leaf $f))
        $fixedCount++
    }
}
foreach ($tmpSub in @("data\mineru", "data\ocr-server")) {
    $p = Join-Path $appDir $tmpSub
    if (Test-Path $p) {
        Get-ChildItem $p -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Write-Ok ("已清理临时目录: " + $tmpSub)
    }
}
# 校验可选 0.6B 草稿模型是否完整（损坏会导致启动失败）
$draftPath = Join-Path $appDir "models\draft.gguf"
if (Test-Path $draftPath) {
    $draftOk = $false
    try {
        $fi = Get-Item $draftPath
        if ($fi.Length -gt 200MB) {
            $fs = [System.IO.File]::OpenRead($draftPath)
            $buf = New-Object byte[] 4
            $read = $fs.Read($buf, 0, 4)
            $fs.Close()
            if ($read -eq 4 -and [System.Text.Encoding]::ASCII.GetString($buf) -eq "GGUF") {
                $draftOk = $true
            }
        }
    } catch {}
    if (-not $draftOk) {
        Remove-Item -Force $draftPath -ErrorAction SilentlyContinue
        Write-Warn "检测到损坏或不完整的 0.6B 草稿模型 (models\draft.gguf)，已自动移除以防卡死启动"
        $fixedCount++
    } else {
        Write-Ok "0.6B CPU 投机加速包 (draft.gguf) 校验完整"
    }
}

# [3/7] 修复 config.json 与端口冲突检测
Write-Step "[3/7] 体检并修复 config.json 与本地端口..."
$cfgPath = Join-Path $appDir "config.json"
$needRewriteCfg = $false
$cfgObj = $null
if (Test-Path $cfgPath) {
    try {
        $cfgObj = Get-Content -Raw -Encoding UTF8 $cfgPath | ConvertFrom-Json
        if (-not $cfgObj.CodeModel) { $needRewriteCfg = $true }
    } catch {
        $needRewriteCfg = $true
    }
} else {
    $needRewriteCfg = $true
}
if ($needRewriteCfg) {
    if (Test-Path $cfgPath) { Copy-Item -Force $cfgPath ($cfgPath + ".bak") -ErrorAction SilentlyContinue }
    $defaultCfg = @{
        PackageName   = "AiDesk"
        CodeModel     = "models\qwen3-4b-instruct-2507-q4_k_m.gguf"
        CodeModelName = "Qwen3 4B"
        ContextSize   = 16384
        MaxTokens     = 4096
        Port          = 18082
    } | ConvertTo-Json
    [System.IO.File]::WriteAllText($cfgPath, $defaultCfg, (New-Object System.Text.UTF8Encoding($false)))
    Write-Ok "已自动重建标准 config.json"
    $fixedCount++
} else {
    Write-Ok ("config.json 格式正常（模型: " + $cfgObj.CodeModelName + "，端口: " + $cfgObj.Port + "）")
}

# [4/7] 校验知识库索引 JSON 完整性
Write-Step "[4/7] 体检本地知识库索引（损坏时自动无损重建）..."
$kbIndex = Join-Path $appDir "data\kb\index.json"
if (Test-Path $kbIndex) {
    try {
        $null = Get-Content -Raw -Encoding UTF8 $kbIndex | ConvertFrom-Json
        Write-Ok "知识库索引 data\kb\index.json 完好"
    } catch {
        Copy-Item -Force $kbIndex ($kbIndex + ".bak") -ErrorAction SilentlyContinue
        Remove-Item -Force $kbIndex -ErrorAction SilentlyContinue
        Get-ChildItem (Join-Path $appDir "data\kb") -Filter "builtin_*.seeded" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        Write-Warn "知识库索引已损坏，已备份并清除；下次启动 AiDesk 将自动无损重建 6 套全语言知识库"
        $fixedCount++
    }
} else {
    Write-Ok "首次启动将自动装载 6 套内置全语言知识库"
}

# [5/7] 核心组件完整性体检
Write-Step "[5/7] 校验主模型、推理引擎与 OCR 运行时完整性..."
$mainModel = Join-Path $appDir "models\qwen3-4b-instruct-2507-q4_k_m.gguf"
if (Test-Path $mainModel) {
    $mfi = Get-Item $mainModel
    $magicOk = $false
    try {
        $fs = [System.IO.File]::OpenRead($mainModel)
        $b = New-Object byte[] 4
        if ($fs.Read($b, 0, 4) -eq 4 -and [System.Text.Encoding]::ASCII.GetString($b) -eq "GGUF") { $magicOk = $true }
        $fs.Close()
    } catch {}
    if ($magicOk -and $mfi.Length -gt 2000MB) {
        Write-Ok ("主模型完整 (" + [math]::Round($mfi.Length / 1GB, 2) + " GB, GGUF 校验通过)")
    } else {
        Write-Err "主模型文件损坏或不完整，请重新运行一键部署脚本补齐"
        $fatalErrors.Add("主模型损坏")
    }
} else {
    Write-Err ("缺少主模型: " + $mainModel)
    $fatalErrors.Add("缺少主模型")
}

$llamaExe = Join-Path $appDir "runtime\llama\llama-server.exe"
if (Test-Path $llamaExe) { Write-Ok "推理引擎 runtime\llama\llama-server.exe 存在" }
else { Write-Err "缺少推理引擎 llama-server.exe"; $fatalErrors.Add("缺少 llama-server.exe") }

$pyExe = Join-Path $appDir "runtime\mineru\python\python.exe"
$ocrModelDir = Join-Path $appDir "runtime\mineru\models\models\OCR\paddleocr_torch"
if ((Test-Path $pyExe) -and (Test-Path $ocrModelDir)) {
    $pyCheck = & $pyExe -c "import pypdf, PIL, cv2; print('PY_OK')" 2>&1
    if ($pyCheck -match "PY_OK") {
        Write-Ok "内置 Python 与 OCR/PDF 依赖自检通过"
    } else {
        Write-Warn ("内置 Python 模块检测异常: " + ($pyCheck -join " "))
    }
} else {
    Write-Err "离线 OCR/PDF 运行时目录不完整 (runtime\mineru)"
    $fatalErrors.Add("缺少 OCR 运行时")
}

# [6/7] 联网自动修复/升级主程序 AiDesk.exe（离线时自动跳过）
Write-Step "[6/7] 检查主程序 AiDesk.exe（有网时可一键拉取最新版自愈）..."
$exePath = Join-Path $appDir "AiDesk.exe"
$needExeRepair = (-not (Test-Path $exePath)) -or ((Get-Item $exePath).Length -lt 50KB)
$latestVer = $null
$latestUrl = $null
$ts = [DateTime]::UtcNow.Ticks
foreach ($vUrl in @(
    "https://ghfast.top/https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/latest-version.json?t=$ts",
    "https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/latest-version.json?t=$ts"
)) {
    try {
        $raw = (& curl.exe -sSL --max-time 5 $vUrl 2>$null) -join "`n"
        if ($raw -and $raw.TrimStart().StartsWith("{")) {
            $j = $raw | ConvertFrom-Json
            if ($j.version -and $j.download_url) {
                $latestVer = $j.version
                $latestUrl = $j.download_url
                break
            }
        }
    } catch {}
}

$curVer = "0.0.0"
if (Test-Path $exePath) {
    try { $curVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exePath).FileVersion } catch {}
}

if ($latestVer -and ($needExeRepair -or ($curVer -notlike "$latestVer*"))) {
    Write-Warn ("检测到主程序可修复/升级: 当前 " + $curVer + " -> 最新 v" + $latestVer)
    $tmpExe = Join-Path $env:TEMP ("AiDesk_repair_" + [Guid]::NewGuid().ToString("N").Substring(0, 6) + ".exe")
    $dlOk = $false
    foreach ($prefix in @("https://ghfast.top/", "https://gh-proxy.com/", "")) {
        $u = $prefix + $latestUrl
        try {
            & curl.exe -sSL --max-time 25 $u -o $tmpExe 2>$null
            if ((Test-Path $tmpExe) -and (Get-Item $tmpExe).Length -gt 80KB) {
                $fs = [System.IO.File]::OpenRead($tmpExe)
                $mz = New-Object byte[] 2
                $r = $fs.Read($mz, 0, 2)
                $fs.Close()
                if ($r -eq 2 -and $mz[0] -eq 0x4D -and $mz[1] -eq 0x5A) {
                    Copy-Item -Force $tmpExe $exePath
                    $dlOk = $true
                    break
                }
            }
        } catch {}
    }
    if (Test-Path $tmpExe) { Remove-Item -Force $tmpExe -ErrorAction SilentlyContinue }
    if ($dlOk) {
        Write-Ok ("已成功拉取并覆盖最新主程序 AiDesk.exe v" + $latestVer + "（含最新 OCR 引擎与 6 套知识库）")
        $fixedCount++
    } elseif ($needExeRepair) {
        Write-Err "当前离线且缺少 AiDesk.exe，请联网后重试"
        $fatalErrors.Add("缺少 AiDesk.exe")
    } else {
        Write-Warn "在线更新拉取跳过，保留本地现有 AiDesk.exe"
    }
} elseif (Test-Path $exePath) {
    Write-Ok ("主程序 AiDesk.exe 完好（版本 " + $curVer + "）")
} else {
    Write-Err "缺少 AiDesk.exe 且当前无网络"
    $fatalErrors.Add("缺少 AiDesk.exe")
}

# [7/7] 检查并补全启动入口脚本
Write-Step "[7/7] 检查并补全快捷启动入口..."
$parentDir = Split-Path -Parent $appDir
$launcherPath = if ((Split-Path -Leaf $appDir) -ieq "AiDesk") { Join-Path $parentDir "启动AiDesk.cmd" } else { Join-Path $appDir "启动AiDesk.cmd" }
if (-not (Test-Path $launcherPath)) {
    $relExe = if ((Split-Path -Leaf $appDir) -ieq "AiDesk") { "%~dp0AiDesk\AiDesk.exe" } else { "%~dp0AiDesk.exe" }
    $cmdBody = "@echo off`r`nset `"AIDESK_EXE=$relExe`"`r`ncd /d `"%SystemDrive%\`"`r`nstart `"`" `"%AIDESK_EXE%`"`r`nexit /b 0`r`n"
    [System.IO.File]::WriteAllText($launcherPath, $cmdBody, [System.Text.Encoding]::ASCII)
    Write-Ok ("已重建启动入口: " + $launcherPath)
    $fixedCount++
} else {
    Write-Ok ("启动入口存在: " + $launcherPath)
}

Write-Host "`n============================================================" -ForegroundColor Cyan
if ($fatalErrors.Count -eq 0) {
    Write-Host ("  修复与体检全部完成！共自动修复/优化 " + $fixedCount + " 项，程序可正常使用。") -ForegroundColor Green
} else {
    Write-Host ("  检测到 " + $fatalErrors.Count + " 项严重缺失: " + ($fatalErrors -join "、")) -ForegroundColor Red
    Write-Host "  请运行【一键联网部署AiDesk.cmd】自动补全缺失的大文件。" -ForegroundColor Yellow
}
Write-Host "============================================================" -ForegroundColor Cyan

if ($fatalErrors.Count -eq 0 -and (Test-Path $exePath)) {
    $ans = Read-Host "是否立即启动 AiDesk？(直接回车或输入 Y 启动，输入 N 退出)"
    if ([string]::IsNullOrWhiteSpace($ans) -or $ans.Trim().ToUpperInvariant() -eq "Y") {
        Set-Location ($env:SystemDrive + "\")
        Start-Process -FilePath $exePath -WorkingDirectory $appDir
        Write-Ok "已启动 AiDesk，本窗口即将安全关闭..."
        Start-Sleep -Seconds 1
    }
}
