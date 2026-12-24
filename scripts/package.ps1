[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$Executable,

    [string]$OutputDirectory,

    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
function Get-Sha256Hex([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '') }
    finally { $sha.Dispose(); $stream.Dispose() }
}
if ([string]::IsNullOrWhiteSpace($Executable)) {
    $Executable = Join-Path $PSScriptRoot "..\artifacts\$Runtime\octetledger.exe"
}
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $PSScriptRoot '..\artifacts\packages'
}

$resolvedExecutable = (Resolve-Path -LiteralPath $Executable).Path
$resolvedOutput = [System.IO.Path]::GetFullPath($OutputDirectory)
$packageName = "OctetLedger-$Version-$Runtime"
$temporaryRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
$stagingRoot = Join-Path $temporaryRoot ("octetledger-package-" + [Guid]::NewGuid().ToString('N'))
$packageDirectory = Join-Path $stagingRoot $packageName
$archivePath = Join-Path $resolvedOutput "$packageName.zip"
$checksumPath = "$archivePath.sha256"

try {
    New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $resolvedOutput -Force | Out-Null

    Copy-Item -LiteralPath $resolvedExecutable -Destination (Join-Path $packageDirectory 'octetledger.exe')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.ps1') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.cmd') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'rollback.ps1') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'process.ps1') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.cmd') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\README.md') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\LICENSE') -Destination $packageDirectory

    if (Test-Path -LiteralPath $archivePath) {
        Remove-Item -LiteralPath $archivePath -Force
    }
    if (Test-Path -LiteralPath $checksumPath) {
        Remove-Item -LiteralPath $checksumPath -Force
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $level = if ([Enum]::IsDefined([IO.Compression.CompressionLevel], 'SmallestSize')) {
        [IO.Compression.CompressionLevel]::SmallestSize
    } else {
        [IO.Compression.CompressionLevel]::Optimal
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($packageDirectory, $archivePath, $level, $false)
    $hash = (Get-Sha256Hex $archivePath).ToLowerInvariant()
    Set-Content -LiteralPath $checksumPath -Value "$hash  $packageName.zip" -Encoding Ascii

    Write-Output "Package: $archivePath"
    Write-Output "SHA-256: $hash"
}
finally {
    $resolvedStaging = [System.IO.Path]::GetFullPath($stagingRoot)
    if ($resolvedStaging.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $resolvedStaging).StartsWith('octetledger-package-', [StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force -ErrorAction SilentlyContinue
    }
}
