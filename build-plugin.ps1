[CmdletBinding()]
param([switch]$LocalTest)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'BetterMusicControl\BetterMusicControl.csproj'
$tests = Join-Path $root 'tests\BetterMusicControl.MediaTests'
$releaseBin = Join-Path $root 'BetterMusicControl\bin\Release'
$packagedDir = Join-Path $releaseBin 'BetterMusicControl'
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "Unexpected plugin version: $version" }
$destination = if ($LocalTest) { Join-Path $root "LocalTest\BetterMusicControl-$version" } else { Join-Path $root 'dist' }
# Stage in a new, private directory. Never clear dist or a running local installation.
$stagingRoot = [System.IO.Directory]::CreateDirectory((Join-Path $root 'obj')).FullName
$dist = (New-Item -ItemType Directory -Path (Join-Path $stagingRoot ("package-" + [guid]::NewGuid().ToString('N')))).FullName

Write-Host 'Building BetterMusicControl (Release)...'
# The release job is often run inside a game-plugin environment without
# outbound NuGet access. Package restore still runs when needed, while the
# vulnerability audit is disabled so a cached/offline build is deterministic.
& dotnet build $project -c Release -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) {
    throw "Build failed (exit $LASTEXITCODE)."
}

$packagedZip = Join-Path $packagedDir 'latest.zip'
if (-not (Test-Path -LiteralPath $packagedZip)) {
    throw "DalamudPackager output not found: $packagedZip"
}

$outZip = Join-Path $dist 'latest.zip'
Copy-Item -LiteralPath $packagedZip -Destination $outZip -Force

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Ensure images/icon.png, LICENSE, and THIRD_PARTY_NOTICES.md are included in latest.zip.
$archive = [System.IO.Compression.ZipFile]::Open($outZip, [System.IO.Compression.ZipArchiveMode]::Update)
try {
    $extraFiles = @(
        @{ Source = (Join-Path $root 'BetterMusicControl\images\icon.png'); Entry = 'images/icon.png' },
        @{ Source = (Join-Path $root 'LICENSE'); Entry = 'LICENSE' },
        @{ Source = (Join-Path $root 'THIRD_PARTY_NOTICES.md'); Entry = 'THIRD_PARTY_NOTICES.md' }
    )
    foreach ($item in $extraFiles) {
        if (-not (Test-Path -LiteralPath $item.Source)) { continue }
        $existing = $archive.GetEntry($item.Entry)
        if ($existing) { $existing.Delete() }
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive,
            $item.Source,
            $item.Entry,
            [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally {
    $archive.Dispose()
}

# Verify slim latest.zip contents (must contain core plugin files and must NOT contain WinRT DLLs).
$verifyArchive = [System.IO.Compression.ZipFile]::OpenRead($outZip)
try {
    $requiredEntries = @(
        'BetterMusicControl.dll',
        'BetterMusicControl.json',
        'images/icon.png',
        'LICENSE',
        'THIRD_PARTY_NOTICES.md'
    )
    $missing = @($requiredEntries | Where-Object { $null -eq $verifyArchive.GetEntry($_) })
    if ($missing.Count -gt 0) {
        throw "Release package is missing required files: $($missing -join ', ')"
    }

    $forbiddenEntries = @(
        'BetterMusicControl.Backend.dll',
        'WinRT.Runtime.dll',
        'Microsoft.Windows.SDK.NET.dll'
    )
    $unexpected = @($forbiddenEntries | Where-Object { $null -ne $verifyArchive.GetEntry($_) })
    if ($unexpected.Count -gt 0) {
        throw "Slim release package unexpectedly contains WinRT dependencies: $($unexpected -join ', ')"
    }
} finally {
    $verifyArchive.Dispose()
}

Write-Host 'Running offline regression tests and verifying the packaged backend...'
& dotnet run --project $tests -c Release -p:NuGetAudit=false -- --package $outZip --smoke
if ($LASTEXITCODE -ne 0) { throw "Offline checks failed (exit $LASTEXITCODE)." }

# Build the companion winrt-deps.zip bundle for the GitHub deps-winrt backup release
# and cross-check exact byte sizes & SHA-256 digests against EmbeddedDependencies.cs.
$depsPathsFile = Join-Path $root 'BetterMusicControl\obj\Release\winrt-deps.paths'
if (-not (Test-Path -LiteralPath $depsPathsFile)) {
    throw "WinRT dependency path list not found: $depsPathsFile"
}

$resolvedDepPaths = @(
    Get-Content -LiteralPath $depsPathsFile -Encoding UTF8 |
        ForEach-Object { $_.Trim() } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        Select-Object -Unique
)

$embeddedDepsSource = Get-Content -LiteralPath (Join-Path $root 'BetterMusicControl\EmbeddedDependencies.cs') -Raw -Encoding UTF8
$expectedSpecs = @{}
$specMatches = [regex]::Matches(
    $embeddedDepsSource,
    'DependencySpec\.Create\(\s*"([^"]+)",\s*([0-9_]+)L,\s*"([0-9a-fA-F]{64})"\s*\)')
foreach ($m in $specMatches) {
    $dllName = $m.Groups[1].Value + '.dll'
    $expectedSpecs[$dllName] = @{
        Bytes = [int64]($m.Groups[2].Value -replace '_', '')
        Sha256 = $m.Groups[3].Value.ToLowerInvariant()
    }
}

$requiredWinRtNames = @('WinRT.Runtime.dll', 'Microsoft.Windows.SDK.NET.dll')
$depsToPack = @()
foreach ($dllName in $requiredWinRtNames) {
    $matchedPath = $resolvedDepPaths | Where-Object { [IO.Path]::GetFileName($_) -ieq $dllName } | Select-Object -First 1
    if (-not $matchedPath -or -not (Test-Path -LiteralPath $matchedPath)) {
        throw "Resolved WinRT dependency not found for bundle: $dllName"
    }

    if (-not $expectedSpecs.ContainsKey($dllName)) {
        throw "EmbeddedDependencies.cs is missing pinned DependencySpec for $dllName"
    }

    $expected = $expectedSpecs[$dllName]
    $actualBytes = (Get-Item -LiteralPath $matchedPath).Length
    $actualHash = (Get-FileHash -LiteralPath $matchedPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualBytes -ne $expected.Bytes -or $actualHash -ne $expected.Sha256) {
        throw "Pinned WinRT digest mismatch for $dllName! EmbeddedDependencies.cs expects $($expected.Bytes) B / $($expected.Sha256), but SDK resolved $actualBytes B / $actualHash ($matchedPath)."
    }

    $depsToPack += @{ Name = $dllName; Path = $matchedPath }
}

$depsZip = Join-Path $dist 'winrt-deps.zip'
$depsArchive = [System.IO.Compression.ZipFile]::Open($depsZip, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($dep in $depsToPack) {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $depsArchive,
            $dep.Path,
            $dep.Name,
            [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally {
    $depsArchive.Dispose()
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$latestHash = (Get-FileHash -LiteralPath $outZip -Algorithm SHA256).Hash.ToLowerInvariant()
$depsHash = (Get-FileHash -LiteralPath $depsZip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $dist 'latest.zip.sha256'), "$latestHash  latest.zip`n", $utf8NoBom)
[IO.File]::WriteAllText((Join-Path $dist 'winrt-deps.zip.sha256'), "$depsHash  winrt-deps.zip`n", $utf8NoBom)

$ready = Join-Path $dist 'verified'
New-Item -ItemType Directory -Path $ready | Out-Null
if ($LocalTest) {
    Expand-Archive -LiteralPath $outZip -DestinationPath $ready
    $manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $ready 'BetterMusicControl.json') | ConvertFrom-Json
    if ($manifest.AssemblyVersion -ne $version) { throw 'Local manifest and build version differ.' }
    $localDll = Join-Path $ready 'BetterMusicControl.dll'
    if ((Get-FileHash $localDll).Hash -ne (Get-FileHash (Join-Path $releaseBin 'BetterMusicControl.dll')).Hash) {
        throw 'Packager reused a stale plugin assembly.'
    }
}
foreach ($name in @('latest.zip', 'winrt-deps.zip', 'latest.zip.sha256', 'winrt-deps.zip.sha256')) {
    Copy-Item -LiteralPath (Join-Path $dist $name) -Destination $ready
}
New-Item -ItemType Directory -Force -Path $destination | Out-Null
foreach ($item in Get-ChildItem -LiteralPath $ready) {
    Copy-Item -LiteralPath $item.FullName -Destination $destination -Recurse -Force
}
# Remove only this invocation's verified staging directory, retaining failed builds for inspection.
$stagePath = (Resolve-Path -LiteralPath $dist).Path
if ((Split-Path -Parent $stagePath) -eq $stagingRoot -and
    (Split-Path -Leaf $stagePath) -match '^package-[0-9a-f]{32}$' -and $stagePath -eq $dist) {
    Remove-Item -LiteralPath $stagePath -Recurse -Force
}
Write-Host "Verified BetterMusicControl $version at $destination"
Write-Host "latest.zip SHA-256:     $latestHash"
Write-Host "winrt-deps.zip SHA-256: $depsHash"
