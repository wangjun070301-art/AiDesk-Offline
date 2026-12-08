[CmdletBinding()]
param(
    [string]$Token,
    [string]$Namespace,
    [string]$RepoName = 'AiDesk-Offline'
)

$ErrorActionPreference = 'Stop'
$releaseRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$pyExe = Join-Path $releaseRoot 'AiDesk-MinerU-Compact\runtime\mineru\python\python.exe'
$stageDir = Join-Path $releaseRoot 'github-release-stage'

if (-not (Test-Path -LiteralPath $pyExe -PathType Leaf)) {
    throw "未找到内置 Python：$pyExe"
}

Write-Host '======================================================' -ForegroundColor Cyan
Write-Host '    AiDesk 分卷一键同步到魔搭社区 (ModelScope CDN)     ' -ForegroundColor Cyan
Write-Host '======================================================' -ForegroundColor Cyan

if ([string]::IsNullOrWhiteSpace($Token)) {
    Write-Host '获取令牌地址：https://modelscope.cn/my/myaccesstoken （复制 SDK Token）' -ForegroundColor Yellow
    $Token = (Read-Host '请粘贴你的魔搭 SDK Token').Trim()
}
if ([string]::IsNullOrWhiteSpace($Namespace)) {
    $Namespace = (Read-Host '请输入你的魔搭用户名 / 组织名（个人主页 URL 里的英文 ID）').Trim()
}
if ([string]::IsNullOrWhiteSpace($Token) -or [string]::IsNullOrWhiteSpace($Namespace)) {
    throw 'Token 或用户名不能为空。'
}

$repoId = "$Namespace/$RepoName"

# 若本地暂存分卷已清理，则从 GitHub v1.0.0 或本地快速拉齐
if (-not (Test-Path -LiteralPath (Join-Path $stageDir 'github-release-manifest.json'))) {
    Write-Host "`n未检测到本地分卷缓存，请先确认需要打包或从本地 AiDesk-MinerU-Compact 生成 1.9 GB 分卷..." -ForegroundColor Yellow
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $srcDir = Join-Path $releaseRoot 'AiDesk-MinerU-Compact'
    $cleanMirror = Join-Path $stageDir 'AiDesk'
    $xdData = '"' + (Join-Path $srcDir 'data') + '"'
    $xdLogs = '"' + (Join-Path $srcDir 'logs') + '"'
    $xdRun = '"' + (Join-Path $srcDir 'run') + '"'
    $null = robocopy.exe "$srcDir" "$cleanMirror" /MIR /MT:16 /XD $xdData $xdLogs $xdRun '__pycache__' /XF '*.pyc' '*.pyo' /NFL /NDL /NJH /NJS /NP /R:1 /W:1
    foreach ($sub in @('data', 'data\sessions', 'logs', 'run')) { New-Item -ItemType Directory -Force -Path (Join-Path $cleanMirror $sub) | Out-Null }
    & (Join-Path $releaseRoot '7za.exe') a -t7z -mx=1 -mmt=on -v1900m (Join-Path $stageDir 'AiDesk-Portable.7z') "$cleanMirror" | Select-Object -Last 6
    Remove-Item $cleanMirror -Recurse -Force
    Copy-Item (Join-Path $releaseRoot '7za.exe') -Destination (Join-Path $stageDir '7za.exe') -Force
    $parts = @(Get-ChildItem -LiteralPath $stageDir -Filter 'AiDesk-Portable.7z.*' | Sort-Object Name)
    $partList = @()
    $totalBytes = [long]0
    foreach ($p in $parts) {
        $h = (Get-FileHash -LiteralPath $p.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $totalBytes += $p.Length
        $partList += [ordered]@{ name = $p.Name; size = $p.Length; sha256 = $h }
    }
    $z7Hash = (Get-FileHash -LiteralPath (Join-Path $stageDir '7za.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifest = [ordered]@{
        version = 'v2.1.0'
        repo = $repoId
        release_tag = 'master'
        total_size = $totalBytes
        extractor = [ordered]@{ name = '7za.exe'; size = (Get-Item (Join-Path $stageDir '7za.exe')).Length; sha256 = $z7Hash }
        parts = $partList
    }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $stageDir 'github-release-manifest.json') -Encoding UTF8
}

$pyScript = @"
import os, sys
from modelscope.hub.api import HubApi

token = sys.argv[1]
repo_id = sys.argv[2]
stage_dir = sys.argv[3]

api = HubApi()
api.login(token)
try:
    api.create_model(repo_id, visibility=5, chinese_name='AiDesk 离线AI助手')
    print('Created public ModelScope repo:', repo_id)
except Exception as e:
    print('Repo create skipped/exists:', e)

files = [f for f in sorted(os.listdir(stage_dir)) if f.startswith('AiDesk-Portable.7z.') or f in ('7za.exe', 'github-release-manifest.json')]
for fn in files:
    fp = os.path.join(stage_dir, fn)
    print(f'Uploading {fn} ({os.path.getsize(fp)/1048576:.1f} MB) to {repo_id} ...', flush=True)
    api.upload_file(path_or_fileobj=fp, path_in_repo=fn, repo_id=repo_id, repo_type='model', commit_message=f'Upload {fn}')
    print(f'Uploaded {fn} OK!', flush=True)
"@

$tmpPy = Join-Path $env:TEMP 'upload_modelscope.py'
[IO.File]::WriteAllText($tmpPy, $pyScript, [System.Text.Encoding]::UTF8)
& $pyExe $tmpPy $Token $repoId $stageDir
$ec = $LASTEXITCODE
Remove-Item $tmpPy -Force -ErrorAction SilentlyContinue
if ($ec -ne 0) { throw "上传魔搭失败，退出码 $ec" }

# 自动把魔搭高速仓库 ID 写入 Install-FromGitHub.ps1 默认参数！
$installerPath = Join-Path $releaseRoot 'Install-FromGitHub.ps1'
$text = [IO.File]::ReadAllText($installerPath, [System.Text.Encoding]::UTF8)
$text = $text -replace "\[string\]\`$ModelScopeRepo = '[^']*'", "[string]`$ModelScopeRepo = '$repoId'"
$utf8Bom = New-Object System.Text.UTF8Encoding($true)
[IO.File]::WriteAllText($installerPath, ($text -replace "`r?`n", "`r`n"), $utf8Bom)

Write-Host "`n======================================================" -ForegroundColor Green
Write-Host "  已成功上传到魔搭高速源：$repoId！" -ForegroundColor Green
Write-Host "  已自动写入 Install-FromGitHub.ps1 第一优先级线路！" -ForegroundColor Green
Write-Host "  运行 git push origin main 后，所有用户立享 50-100 MB/s 满速下载！" -ForegroundColor Green
Write-Host "======================================================" -ForegroundColor Green
