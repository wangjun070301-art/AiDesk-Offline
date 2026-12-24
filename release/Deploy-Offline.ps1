[CmdletBinding()]
param([string]$Destination)

$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitOperatingSystem) { throw '需要 64 位 Windows。' }
if (!$Destination) { $Destination = Join-Path $PSScriptRoot 'AiDesk' }
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination).TrimEnd('\')
if (Test-Path -LiteralPath $target) { throw "目标已存在，请指定新目录，避免覆盖原文件：$target" }
$parent = Get-Item -LiteralPath ([IO.Path]::GetDirectoryName($target)) -Force
if (!$parent.PSIsContainer -or $parent.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw '需要已存在的本地父目录。' }

Write-Host '正在校验离线安装文件…'
$manifest = Join-Path $PSScriptRoot 'checksums.json'
if ((Get-FileHash -LiteralPath $manifest).Hash -ne '__CHECKSUMS_HASH__') { throw '安装清单校验失败。' }
$checks = Get-Content -LiteralPath $manifest -Raw -Encoding ASCII | ConvertFrom-Json
$sevenZip = Join-Path $PSScriptRoot '7za.exe'
if ((Get-FileHash -LiteralPath $sevenZip).Hash -ne $checks.tool) { throw '解压工具校验失败。' }
$parts = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'AiDesk.7z.*' -File -Force)
if (!$parts.Count -or $parts.Count -ne $checks.volumes.Count) { throw '分卷数量不符，请完整复制 USB 目录。' }
for ($i = 0; $i -lt $parts.Count; $i++) {
    $name = 'AiDesk.7z.{0:D3}' -f ($i + 1)
    if ((Get-FileHash -LiteralPath "$PSScriptRoot\$name").Hash -ne $checks.volumes[$i]) { throw "分卷校验失败：$name" }
}
$drive = [IO.DriveInfo]::new($parent.Root.FullName)
if ($drive.AvailableFreeSpace -lt $checks.unpackedBytes) { throw '目标磁盘可用空间不足。' }

Write-Host '正在解压到新目录…'
$stage = Join-Path $parent.FullName ('AiDesk-install-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    & $sevenZip x '-y' "-o$stage" "$PSScriptRoot\AiDesk.7z.001"
    if ($LASTEXITCODE -ne 0) { throw '解压失败。' }
    [IO.Directory]::Move($stage, $target)
} finally {
    if ([IO.Directory]::Exists($stage) -and [IO.Path]::GetDirectoryName($stage) -eq $parent.FullName) {
        [IO.Directory]::Delete($stage, $true)
    }
}
Write-Host "安装完成。请双击 $target\START.cmd"
