[CmdletBinding()]
param(
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$releaseRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $releaseRoot
$packageRoot = Join-Path $releaseRoot 'AiDesk-MinerU-Compact'
$sevenZip = Join-Path $releaseRoot '7za.exe'
$manifestPath = Join-Path $releaseRoot 'deployment-manifest.json'
$patchZip = Join-Path $releaseRoot 'aidesk-update.zip'

if (-not $SkipBuild) {
    Write-Host '== 编译源码并运行单元测试 ==' -ForegroundColor Cyan
    & cmd /c (Join-Path $repoRoot 'recovered\AiDesk\build.cmd')
    if ($LASTEXITCODE -ne 0) { throw 'build.cmd 执行失败。' }
    Copy-Item -LiteralPath (Join-Path $repoRoot 'recovered\AiDesk\build\AiDesk.exe') -Destination (Join-Path $packageRoot 'AiDesk.exe') -Force
}

Write-Host '== 收集补丁文件并重建 aidesk-update.zip ==' -ForegroundColor Cyan
$patchRelPaths = [System.Collections.Generic.List[string]]::new()
foreach ($fixed in @('AiDesk.exe', 'config.json', 'README.txt', 'runtime/mineru/offline_bootstrap.py')) {
    $full = Join-Path $packageRoot ($fixed.Replace('/', '\'))
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        throw "缺少补丁文件：$fixed"
    }
    $patchRelPaths.Add($fixed)
}

$llamaDir = Join-Path $packageRoot 'runtime\llama'
$coreLlamaFiles = @(
    'ggml-base.dll',
    'ggml-cpu-alderlake.dll',
    'ggml-cpu-cannonlake.dll',
    'ggml-cpu-cascadelake.dll',
    'ggml-cpu-cooperlake.dll',
    'ggml-cpu-haswell.dll',
    'ggml-cpu-icelake.dll',
    'ggml-cpu-ivybridge.dll',
    'ggml-cpu-piledriver.dll',
    'ggml-cpu-sandybridge.dll',
    'ggml-cpu-sapphirerapids.dll',
    'ggml-cpu-skylakex.dll',
    'ggml-cpu-sse42.dll',
    'ggml-cpu-x64.dll',
    'ggml-cpu-zen4.dll',
    'ggml-vulkan.dll',
    'ggml.dll',
    'libomp.dll',
    'LICENSE-LLVM-OpenMP',
    'llama-common.dll',
    'llama-server-impl.dll',
    'llama-server.exe',
    'llama.dll',
    'mtmd.dll'
)
$llamaNames = [System.Collections.Generic.List[string]]::new()
foreach ($name in $coreLlamaFiles) {
    $full = Join-Path $llamaDir $name
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        throw "缺少核心 llama 运行库文件：$name"
    }
    $patchRelPaths.Add("runtime/llama/$name")
    $llamaNames.Add($name)
}

$stageDir = Join-Path $env:TEMP ('aidesk-patch-stage-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
try {
    $fileEntries = @()
    foreach ($rel in $patchRelPaths) {
        $src = Join-Path $packageRoot ($rel.Replace('/', '\'))
        $dst = Join-Path $stageDir ($rel.Replace('/', '\'))
        New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
        Copy-Item -LiteralPath $src -Destination $dst -Force
        $hash = (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash.ToLowerInvariant()
        $fileEntries += [ordered]@{
            path = $rel
            sha256 = $hash
        }
    }

    if (Test-Path -LiteralPath $patchZip) {
        Remove-Item -LiteralPath $patchZip -Force
    }
    Push-Location $stageDir
    try {
        & $sevenZip a -tzip -mx=5 $patchZip '*' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw '7za 打包 aidesk-update.zip 失败。' }
    } finally {
        Pop-Location
    }

    $patchHash = (Get-FileHash -LiteralPath $patchZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $manifest.patch.sha256 = $patchHash
    $manifest.patch.files = $fileEntries
    $manifest.patch.remove_runtime_llama_except = $llamaNames.ToArray()

    $manifestJson = $manifest | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($manifestPath, $manifestJson, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "补丁包重建完成：$patchZip ($patchHash)" -ForegroundColor Green
    Write-Host "清单已同步更新：$manifestPath（共 $($fileEntries.Count) 个补丁文件）" -ForegroundColor Green
} finally {
    Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
}
