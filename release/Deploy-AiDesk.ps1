[CmdletBinding()]
param(
    [switch]$NoStart
)

$ErrorActionPreference = 'Stop'
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$driveRoot = [IO.Path]::GetPathRoot($scriptRoot)
$drive = [IO.DriveInfo]::new($driveRoot)
$packageRoot = Join-Path $scriptRoot 'AiDesk-MinerU-Compact'
$cache = Join-Path $env:TEMP 'aidesk-deploy'
$tools = Join-Path $cache 'tools'
$temp = Join-Path $cache 'tmp'
$manifest = Get-Content -LiteralPath (Join-Path $scriptRoot 'deployment-manifest.json') -Raw | ConvertFrom-Json
$fat32Limit = 4294967295L

function Write-Step([string]$Message) {
    Write-Host "`n== $Message ==" -ForegroundColor Cyan
}

function Test-Fat32Boundary {
    if ($drive.DriveFormat -ne 'FAT32') { return }
    foreach ($file in Get-ChildItem -LiteralPath $scriptRoot -File -Recurse -ErrorAction SilentlyContinue) {
        if ($file.Length -gt $fat32Limit) {
            throw "FAT32 cannot store this file: $($file.FullName)"
        }
    }
}

function Test-PayloadSize([string]$Path, $Part) {
    $item = Get-Item -LiteralPath $Path
    if ($item.Length -ne $Part.size -or $item.Length -gt $fat32Limit) {
        throw "Payload has the wrong size: $($Part.name)"
    }
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Part.sha256) {
        throw "Payload checksum mismatch: $($Part.name)"
    }
}

function Get-File([string]$Url, [string]$Destination, [string]$Sha256) {
    if ((Test-Path -LiteralPath $Destination) -and $Sha256 -and
        (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash.Equals($Sha256, [StringComparison]::OrdinalIgnoreCase)) {
        Write-Host "Verified: $(Split-Path $Destination -Leaf)"
        return
    }
    if (-not $Url) { throw "Required payload is missing: $Destination" }
    $partial = "$Destination.partial"
    New-Item -ItemType Directory -Force -Path (Split-Path $Destination -Parent) | Out-Null
    & curl.exe -L --fail --retry 5 --retry-delay 3 -C - --output $partial $Url
    if ($LASTEXITCODE -ne 0) {
        throw "Download failed: $Url. Run again to resume."
    }
    if ($Sha256) {
        $actual = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
        if (-not $actual.Equals($Sha256, [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $partial -Force
            throw "Checksum mismatch: $Url"
        }
    }
    Move-Item -LiteralPath $partial -Destination $Destination -Force
}

function Assert-ResolvedPath([string]$Path, [string]$Parent) {
    $resolvedParent = [IO.Path]::GetFullPath($Parent).TrimEnd('\') + '\'
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    if (-not $resolvedPath.StartsWith($resolvedParent, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing path outside deployment directory: $Path"
    }
    return $resolvedPath
}

try {
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'AiDesk requires 64-bit Windows 10 or 11.' }
    if (-not $IsWindows -and $PSVersionTable.PSVersion.Major -ge 6) { throw 'This deployment script supports Windows only.' }
    Test-Fat32Boundary
    if (Test-Path -LiteralPath $packageRoot) {
        $pidFile = Join-Path $packageRoot 'run\server.pid'
        if (Test-Path -LiteralPath $pidFile -PathType Leaf) {
            $serverPid = 0
            if (-not [int]::TryParse((Get-Content -LiteralPath $pidFile -Raw).Trim(), [ref]$serverPid)) {
                throw 'The local model PID file is invalid. Close AiDesk before retrying.'
            }
            $server = Get-CimInstance Win32_Process -Filter "ProcessId = $serverPid" -ErrorAction SilentlyContinue
            if ($server -and $server.ExecutablePath -eq (Join-Path $packageRoot 'runtime\llama\llama-server.exe')) {
                Invoke-CimMethod -InputObject $server -MethodName Terminate | Out-Null
                Start-Sleep -Milliseconds 500
            }
        }
        $existing = Get-Process -Name AiDesk -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -eq (Join-Path $packageRoot 'AiDesk.exe') } catch { $false }
        }
        if ($existing) { throw 'Close the running AiDesk before deploying an update.' }
    }
    $requiredSpace = $manifest.required_free_bytes
    if ($drive.DriveFormat -eq 'FAT32' -and $temp.StartsWith($driveRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'TEMP must be on a non-FAT32 drive. Set TEMP to an NTFS directory before running again.'
    }
    $tempDrive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($temp))
    if ($tempDrive.AvailableFreeSpace -lt $requiredSpace) {
        throw "At least $([math]::Round($requiredSpace / 1GB, 1)) GiB of temporary space is required."
    }
    if ($drive.AvailableFreeSpace -lt $manifest.package_bytes) {
        throw "At least $([math]::Round($manifest.package_bytes / 1GB, 1)) GiB of destination space is required."
    }
    Write-Step 'Download split archives (each smaller than 4 GiB)'
    foreach ($part in $manifest.parts) {
        if ($part.size -gt $fat32Limit) { throw "A manifest part exceeds the FAT32 limit: $($part.name)" }
        $localPart = Join-Path $scriptRoot $part.name
        if (-not (Test-Path -LiteralPath $localPart -PathType Leaf)) {
            Get-File $part.url $localPart $part.sha256
        }
        $actualHash = (Get-FileHash -LiteralPath $localPart -Algorithm SHA256).Hash
        if ($actualHash -ne $part.sha256 -or (Get-Item -LiteralPath $localPart).Length -ne $part.size) {
            throw "Payload size or checksum mismatch: $($part.name)"
        }
    }
    Write-Step 'Download portable extraction tool'
    $sevenZip = Join-Path $scriptRoot '7za.exe'
    if (-not (Test-Path -LiteralPath $sevenZip -PathType Leaf)) {
        $sevenZip = Join-Path $tools '7za.exe'
        Get-File $manifest.tools.seven_zip.url $sevenZip $manifest.tools.seven_zip.sha256
    }
    if ((Get-FileHash -LiteralPath $sevenZip -Algorithm SHA256).Hash -ne $manifest.tools.seven_zip.sha256) {
        throw 'Extraction tool checksum mismatch.'
    }
    Write-Step 'Assemble AiDesk'
    if (Test-Path -LiteralPath $packageRoot) {
        if (Test-Path -LiteralPath (Join-Path $packageRoot 'config.json')) {
            Write-Host 'Existing package found; applying and verifying the update.'
        } else {
            throw "Destination is not empty: $packageRoot. Rename it before deploying."
        }
    } else {
        $archiveTemp = Join-Path $temp 'base'
        if (Test-Path -LiteralPath $archiveTemp) {
            $resolved = Assert-ResolvedPath $archiveTemp $temp
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
        $assemblyTemp = Join-Path $temp 'package'
        if (Test-Path -LiteralPath $assemblyTemp) {
            $resolved = Assert-ResolvedPath $assemblyTemp $temp
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
        New-Item -ItemType Directory -Force -Path $archiveTemp, $assemblyTemp | Out-Null
        & $sevenZip x "-o$archiveTemp" '-y' (Join-Path $scriptRoot $manifest.parts[0].name)
        if ($LASTEXITCODE -ne 0) { throw 'Archive extraction failed. Check all split volumes.' }
        $baseArchive = Get-ChildItem -LiteralPath $archiveTemp -Filter '*.7z' -File | Select-Object -First 1
        if (-not $baseArchive) { throw 'The reconstructed base archive is missing.' }
        & $sevenZip x "-o$assemblyTemp" '-y' $baseArchive
        if ($LASTEXITCODE -ne 0) { throw 'Inner archive extraction failed.' }
        Move-Item -LiteralPath (Join-Path $assemblyTemp $manifest.package) -Destination $packageRoot
    }
    Write-Step 'Install NVIDIA/AMD acceleration and startup optimization'
    $patch = Join-Path $scriptRoot $manifest.patch.file
    if ((Get-FileHash -LiteralPath $patch -Algorithm SHA256).Hash -ne $manifest.patch.sha256) {
        throw 'Update package checksum mismatch.'
    }
    $patchExtract = Join-Path $temp 'aidesk-update-files'
    if (Test-Path -LiteralPath $patchExtract) {
        $resolved = Assert-ResolvedPath $patchExtract $temp
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $patchExtract | Out-Null
    & $sevenZip x "-o$patchExtract" '-y' $patch
    if ($LASTEXITCODE -ne 0) { throw 'Update package extraction failed.' }
    foreach ($file in $manifest.patch.files) {
        $relative = $file.path.Replace('/', '\')
        $source = Assert-ResolvedPath (Join-Path $patchExtract $relative) $patchExtract
        $destination = Assert-ResolvedPath (Join-Path $packageRoot $relative) $packageRoot
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing update file: $($file.path)" }
        if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $file.sha256) {
            throw "Update checksum mismatch: $($file.path)"
        }
        New-Item -ItemType Directory -Force -Path (Split-Path $destination -Parent) | Out-Null
        Copy-Item -LiteralPath $source -Destination $destination -Force
    }
    foreach ($file in $manifest.patch.remove_runtime_llama_except) {
        if ($file -match '[\\/]|\.\.') { throw 'Invalid patch removal entry.' }
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $packageRoot 'runtime\llama') -File) {
        if ($manifest.patch.remove_runtime_llama_except -notcontains $file.Name) {
            Remove-Item -LiteralPath $file.FullName -Force
        }
    }
    Write-Step 'Verify offline package'
    $oversized = Get-ChildItem -LiteralPath $packageRoot -File -Recurse | Where-Object Length -gt $fat32Limit
    if ($oversized) { throw "Package contains a file larger than 4 GiB: $($oversized[0].FullName)" }
    $required = @('AiDesk.exe', 'START.cmd', 'config.json', 'runtime\llama\llama-server.exe', 'runtime\llama\ggml-vulkan.dll', 'runtime\mineru\python\python.exe')
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $packageRoot $relative) -PathType Leaf)) { throw "Missing required file: $relative" }
    }
    $model = Join-Path $packageRoot 'models\qwen3-4b-instruct-2507-q4_k_m.gguf'
    if ((Get-FileHash -LiteralPath $model -Algorithm SHA256).Hash -ne $manifest.model_sha256) {
        throw 'Model checksum does not match the verified Qwen3 4B model.'
    }
    $deviceList = & (Join-Path $packageRoot 'runtime\llama\llama-server.exe') --list-devices 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Local inference runtime failed to start.' }
    $deviceList | Set-Content -LiteralPath (Join-Path $scriptRoot 'deployment-devices.txt') -Encoding utf8
    Write-Host ($deviceList -join [Environment]::NewLine)
    Write-Step 'Deployment succeeded'
    Write-Host 'All runtime and model files are local. No Python or internet is needed to use AiDesk.'
    if (-not $NoStart) { Start-Process -FilePath (Join-Path $packageRoot 'START.cmd') -WorkingDirectory $packageRoot }
} catch {
    Write-Error $_
    exit 1
}
