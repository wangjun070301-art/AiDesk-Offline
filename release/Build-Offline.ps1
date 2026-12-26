[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExePath,
    [Parameter(Mandatory)][string]$OutputDir,
    [string]$LightModel,
    [string]$SourceRoot
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
    $compactCandidate = Join-Path $PSScriptRoot 'AiDesk-MinerU-Compact'
    $portableCandidate = Join-Path $PSScriptRoot 'v4.0.0\Portable'
    $source = if (Test-Path -LiteralPath $compactCandidate -PathType Container) { $compactCandidate } else { $portableCandidate }
} else {
    $source = $SourceRoot
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir).TrimEnd('\')
if (($output + '\').StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase) -or
    ((Test-Path -LiteralPath $output) -and
        (-not [IO.Directory]::Exists($output) -or (Get-Item -LiteralPath $output -Force).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $output -Force | Select-Object -First 1)))) {
    throw "输出目录必须为空，且不能位于原便携包内：$output"
}

$manifest = Get-Content -LiteralPath "$PSScriptRoot\deployment-manifest.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$main = 'models\qwen3-4b-instruct-2507-q4_k_m.gguf'
$configHash = ($manifest.patch.files | Where-Object path -eq 'config.json').sha256
if ((Get-FileHash -LiteralPath "$source\$main").Hash -ne $manifest.model_sha256 -or
    (Get-FileHash -LiteralPath "$source\config.json").Hash -ne $configHash -or
    (Get-FileHash -LiteralPath "$PSScriptRoot\7za.exe").Hash -ne $manifest.tools.seven_zip.sha256) {
    throw '主模型、出厂配置或 7za.exe 校验失败。'
}
$exe = Get-Item -LiteralPath $ExePath
if ($exe.PSIsContainer -or !$exe.Length) { throw '需要编译后的 AiDesk.exe。' }
if ($LightModel) {
    $light = Get-Item -LiteralPath $LightModel
    if ((Get-FileHash -LiteralPath $light.FullName).Hash -ne '6a1a2eb6d15622bf3c96857206351ba97e1af16c30d7a74ee38970e434e9407e') {
        throw '轻量模型校验失败。'
    }
    $license = Get-Item -LiteralPath (Join-Path $light.DirectoryName 'LICENSE')
}

$portable = Join-Path $output 'Portable'
$usb = Join-Path $output 'USB'
foreach ($dir in $usb, "$portable\runtime\mineru", "$portable\data\sessions", "$portable\logs", "$portable\run") {
    [IO.Directory]::CreateDirectory($dir) | Out-Null
}
[IO.File]::Copy($exe.FullName, "$portable\AiDesk.exe")
[IO.File]::Copy("$PSScriptRoot\START.cmd", "$portable\START.cmd")
[IO.File]::Copy("$PSScriptRoot\..\recovered\AiDesk\offline_bootstrap.py", "$portable\runtime\mineru\offline_bootstrap.py")
$files = @($main, 'config.json', 'LICENSE-qwen3.txt', 'LICENSE.html', 'license.txt', 'NOTICE')
foreach ($guide in 'Python_Latest_Guide','CSharp_Latest_Guide','Java_Latest_Guide','Cpp_Web_Linux_Guide','Python_CSharp_Frameworks_Patterns','Dev_General_Guide') {
    $files += "data\kb\builtin\$guide.md"
}
foreach ($name in $manifest.patch.remove_runtime_llama_except) {
    if ($name -notmatch '^[a-z0-9_-]+(\.dll|\.exe)?$') { throw "无效的运行库文件名：$name" }
    $files += "runtime\llama\$name"
}
foreach ($file in $files) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName("$portable\$file")) | Out-Null
    [IO.File]::Copy("$source\$file", "$portable\$file")
}
if ($LightModel) {
    [IO.File]::Copy($light.FullName, "$portable\models\qwen2.5-1.5b-instruct-q4_k_m.gguf")
    [IO.File]::Copy($license.FullName, "$portable\LICENSE-qwen2.5.txt")
}
foreach ($dir in 'runtime\libreoffice','runtime\mineru\python','runtime\mineru\models') {
    & "$env:SystemRoot\System32\robocopy.exe" "$source\$dir" "$portable\$dir" /E /XJ /MT:8 /R:1 /W:1 /NFL /NDL /NJH /NP /XD __pycache__ /XF *.pyc *.pyo *.log *.tmp
    if ($LASTEXITCODE -ge 8) { throw "复制运行组件失败：$dir" }
}
foreach ($file in 'runtime\llama\llama-server.exe','runtime\llama\ggml-vulkan.dll','runtime\mineru\python\python.exe','runtime\libreoffice\program\soffice.exe') {
    if (![IO.File]::Exists("$portable\$file")) { throw "缺少运行组件：$file" }
}
$size = Get-ChildItem -LiteralPath $portable -Recurse -Force -File | Measure-Object Length -Maximum -Sum
if ($size.Maximum -ge 4GB) { throw '便携包内存在 FAT32 无法存储的文件。' }

[IO.File]::Copy("$PSScriptRoot\7za.exe", "$usb\7za.exe")
Push-Location -LiteralPath $portable
try {
    & "$usb\7za.exe" a -t7z -mx=1 -mmt=4 -v3900m "$usb\AiDesk.7z" '*'
    if ($LASTEXITCODE -ne 0) { throw '分卷打包失败。' }
} finally {
    Pop-Location
}
$parts = @(Get-ChildItem -LiteralPath $usb -Filter 'AiDesk.7z.*' -File | Sort-Object Name)
if (!$parts.Count -or ($parts | Where-Object Length -ge 4GB)) { throw '分卷大小异常。' }
$checks = [ordered]@{
    unpackedBytes = [long]$size.Sum
    tool = $manifest.tools.seven_zip.sha256
    volumes = @($parts | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName).Hash })
}
$checks | ConvertTo-Json | Set-Content -LiteralPath "$usb\checksums.json" -Encoding ASCII
$hash = (Get-FileHash -LiteralPath "$usb\checksums.json").Hash
$deploy = [IO.File]::ReadAllText("$PSScriptRoot\Deploy-Offline.ps1").Replace('__CHECKSUMS_HASH__', $hash)
[IO.File]::WriteAllText("$usb\Deploy-Offline.ps1", $deploy, [Text.UTF8Encoding]::new($true))
[IO.File]::Copy("$PSScriptRoot\INSTALL.cmd", "$usb\INSTALL.cmd")
Write-Host "已生成便携版及离线分卷：$output"
