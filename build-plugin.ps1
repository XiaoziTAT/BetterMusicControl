$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'BetterMusicControl\BetterMusicControl.csproj'
$dist = Join-Path $root 'dist'

if (Test-Path -LiteralPath $dist) {
    Remove-Item -LiteralPath $dist -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $dist | Out-Null

Write-Host 'Building BetterMusicControl (Release)...'
# The release job is often run inside a game-plugin environment without
# outbound NuGet access. Package restore still runs when needed, while the
# vulnerability audit is disabled so a cached/offline build is deterministic.
& dotnet build $project -c Release -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) {
    throw "Build failed (exit $LASTEXITCODE)."
}

$packagedZip = Join-Path $root 'BetterMusicControl\bin\Release\BetterMusicControl\latest.zip'
if (-not (Test-Path -LiteralPath $packagedZip)) {
    throw "DalamudPackager output not found: $packagedZip"
}

$outZip = Join-Path $dist 'latest.zip'
Copy-Item -LiteralPath $packagedZip -Destination $outZip -Force

# Ensure images/icon.png is included inside latest.zip for offline/local icon display
$iconPath = Join-Path $root 'BetterMusicControl\images\icon.png'
if (Test-Path -LiteralPath $iconPath) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::Open($outZip, [System.IO.Compression.ZipArchiveMode]::Update)
    try {
        $existing = $archive.GetEntry('images/icon.png')
        if ($existing) { $existing.Delete() }
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $iconPath, 'images/icon.png', [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    } finally {
        $archive.Dispose()
    }
}

# Keep the upstream MIT notices and this project's license alongside the
# adapted native QQ / KuGou reader code in the distributed package.
foreach ($extraName in @('LICENSE', 'THIRD_PARTY_NOTICES.md')) {
    $extraPath = Join-Path $root $extraName
    if (-not (Test-Path -LiteralPath $extraPath)) { continue }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::Open($outZip, [System.IO.Compression.ZipArchiveMode]::Update)
    try {
        $existing = $archive.GetEntry($extraName)
        if ($existing) { $existing.Delete() }
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $extraPath, $extraName, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    } finally {
        $archive.Dispose()
    }
}

# Verify required runtime dependencies are present inside latest.zip
Add-Type -AssemblyName System.IO.Compression.FileSystem
$verifyArchive = [System.IO.Compression.ZipFile]::OpenRead($outZip)
try {
    $requiredEntries = @(
        'BetterMusicControl.dll',
        'BetterMusicControl.json',
        'images/icon.png',
        'Microsoft.Windows.SDK.NET.dll',
        'WinRT.Runtime.dll'
    )
    $missing = @($requiredEntries | Where-Object { $null -eq $verifyArchive.GetEntry($_) })
    if ($missing.Count -gt 0) {
        throw "Release package is missing required files: $($missing -join ', ')"
    }
} finally {
    $verifyArchive.Dispose()
}

$hash = (Get-FileHash -LiteralPath $outZip -Algorithm SHA256).Hash.ToLowerInvariant()
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $dist 'latest.zip.sha256'), "$hash  latest.zip`n", $utf8NoBom)

Get-ChildItem -LiteralPath $dist | Select-Object Name, Length | Format-Table -AutoSize
Write-Host "SHA-256: $hash"
Write-Host "Plugin release package ready at $outZip"
