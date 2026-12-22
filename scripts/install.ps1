$ErrorActionPreference = "Stop"

# Installs a published Ahova Bridge release. The operator archive is checked against the
# release's SHA-256 before anything is unpacked, and the container image is pinned to that
# release in .env. Nothing here follows a mutable "latest" image tag.
$releaseBase = if ($env:AHOVA_BRIDGE_RELEASE_URL) { $env:AHOVA_BRIDGE_RELEASE_URL } else { "https://github.com/IlyaBaikou/Ahova-Bridge/releases/download" }
$imageRepository = "ghcr.io/ilyabaikou/ahova-bridge"
$version = $env:AHOVA_BRIDGE_VERSION
$requestedVersion = $version
$allowUnprotected = $env:AHOVA_BRIDGE_ALLOW_UNPROTECTED -eq "true"
$installDirectory = if ($env:AHOVA_BRIDGE_INSTALL_DIR) { $env:AHOVA_BRIDGE_INSTALL_DIR } else { Join-Path (Get-Location) "ahova-bridge" }
$setupUrl = "http://127.0.0.1:7433"

# Downloads ahova-bridge-<version>.tar.gz, verifies it, and unpacks it into $Directory.
function Get-AhovaBridgeRelease([string]$Version, [string]$Directory) {
    $archive = "ahova-bridge-$Version.tar.gz"
    $archivePath = Join-Path $Directory $archive
    Invoke-WebRequest "$releaseBase/$Version/$archive" -OutFile $archivePath -UseBasicParsing
    $expected = $env:AHOVA_BRIDGE_SHA256
    if (-not $expected) {
        $checksumPath = Join-Path $Directory "archive.sha256"
        try {
            Invoke-WebRequest "$releaseBase/$Version/ahova-bridge-$Version.sha256" -OutFile $checksumPath -UseBasicParsing
        } catch {
            throw "Release $Version has no published checksum. Nothing was changed."
        }
        $expected = ((Get-Content $checksumPath -TotalCount 1) -split '\s+')[0]
    }
    $expected = "$expected".Trim().ToLowerInvariant()
    if ($expected -notmatch '^[0-9a-f]{64}$') { throw "The checksum for $Version is malformed. Nothing was changed." }
    $actual = (Get-FileHash -Algorithm SHA256 -Path $archivePath).Hash.ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "Checksum mismatch for $archive (expected $expected, got $actual). Nothing was changed."
    }
    $entries = @(tar -tzf $archivePath)
    if ($LASTEXITCODE -ne 0) { throw "$archive could not be read. Nothing was changed." }
    if ($entries | Where-Object { $_ -match '(^[/\\]|^[A-Za-z]:|(^|[/\\])\.\.([/\\]|$))' }) {
        throw "$archive contains an unsafe path. Nothing was changed."
    }
    tar -xzf $archivePath -C $Directory
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path (Join-Path $Directory "ahova-bridge/compose.yaml"))) {
        throw "$archive is not an Ahova Bridge operator archive. Nothing was changed."
    }
    Write-Host "Verified $archive (sha256 $actual)."
}

# Prefers the immutable digest recorded by the release; older releases pin their version tag.
function Get-AhovaBridgeImage([string]$Version, [string]$Directory) {
    $releaseEnv = Join-Path $Directory "ahova-bridge/release.env"
    if (Test-Path $releaseEnv) {
        $pattern = '^AHOVA_BRIDGE_IMAGE=(' + [regex]::Escape($imageRepository) + ':[A-Za-z0-9._-]+@sha256:[0-9a-f]{64})$'
        foreach ($line in Get-Content $releaseEnv) {
            if ($line -cmatch $pattern) { return $Matches[1] }
        }
    }
    return "${imageRepository}:$($Version -replace '^v', '')"
}

function Set-AhovaBridgeEnv([string]$Path, [string]$Key, [string]$Value) {
    $lines = if (Test-Path $Path) { @(Get-Content $Path -Encoding UTF8 | Where-Object { $_ -notmatch "^$([regex]::Escape($Key))=" }) } else { @() }
    [System.IO.File]::WriteAllLines($Path, [string[]](@($lines) + "$Key=$Value"),
        [System.Text.UTF8Encoding]::new($false))
}

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw "Docker Desktop is required. Install it and start Docker before running this installer."
}
docker compose version | Out-Null
if (-not (Get-Command tar -ErrorAction SilentlyContinue)) {
    throw "tar is required to unpack the release files. It ships with Windows 10 1803 and later."
}

if (-not $version) {
    Write-Host "Finding the latest stable Ahova Bridge release..."
    $release = Invoke-RestMethod "https://api.github.com/repos/IlyaBaikou/Ahova-Bridge/releases/latest" -Headers @{ Accept = "application/vnd.github+json" }
    $version = $release.tag_name
    if (-not $version) { throw "Could not determine the latest stable release. Set AHOVA_BRIDGE_VERSION to a release tag and try again." }
}
if ($version -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$') {
    throw "`"$version`" is not a release tag such as v0.2.0."
}

if ((Test-Path $installDirectory) -and (Get-ChildItem $installDirectory -Force -ErrorAction SilentlyContinue) -and -not (Test-Path (Join-Path $installDirectory "compose.yaml"))) {
    throw "$installDirectory is not empty. Set AHOVA_BRIDGE_INSTALL_DIR to another folder."
}

$downloadDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "ahova-bridge-install-$([System.Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force -Path $downloadDirectory | Out-Null
try {
    Write-Host "Downloading Ahova Bridge $version..."
    Get-AhovaBridgeRelease $version $downloadDirectory
    # release.env first shipped with the release that locks the setup page behind the setup
    # token. An older release leaves that page open to every local program, so asking for
    # one by tag needs an explicit opt-in, exactly as "ahova-bridge.ps1 update" does.
    if (-not (Test-Path (Join-Path $downloadDirectory "ahova-bridge/release.env"))) {
        if ($requestedVersion -and -not $allowUnprotected) {
            throw "Release $version predates the setup token: its setup page is open to any local program. Nothing was changed. To install it anyway, set AHOVA_BRIDGE_ALLOW_UNPROTECTED=true"
        }
        Write-Warning "Release $version predates the setup token. Its setup page is open to any local program on this computer; update as soon as a newer release is available."
    }
    $image = Get-AhovaBridgeImage $version $downloadDirectory

    New-Item -ItemType Directory -Force -Path (Join-Path $installDirectory "family-files") | Out-Null
    Write-Host "Installing Ahova Bridge $version in $installDirectory..."
    $source = Join-Path $downloadDirectory "ahova-bridge"
    Copy-Item (Join-Path $source "compose.yaml") (Join-Path $installDirectory "compose.yaml") -Force
    Copy-Item (Join-Path $source ".env.example") (Join-Path $installDirectory ".env.example") -Force
    Copy-Item (Join-Path $source "ahova-bridge.ps1") (Join-Path $installDirectory "ahova-bridge.ps1") -Force
} finally {
    Remove-Item $downloadDirectory -Recurse -Force -ErrorAction SilentlyContinue
}

$envPath = Join-Path $installDirectory ".env"
if (-not (Test-Path $envPath)) {
    Copy-Item (Join-Path $installDirectory ".env.example") $envPath
}
Set-AhovaBridgeEnv $envPath "AHOVA_BRIDGE_VERSION" $version
Set-AhovaBridgeEnv $envPath "AHOVA_BRIDGE_IMAGE" $image
Write-Host "Pinned container image $image"

Push-Location $installDirectory
try {
    # Native commands do not raise PowerShell errors; stop here rather than wait for a
    # container that was never started.
    if ($env:AHOVA_BRIDGE_SKIP_PULL -ne "true") {
        docker compose pull
        if ($LASTEXITCODE -ne 0) { throw "docker compose pull failed with exit code $LASTEXITCODE. Check the registry connection and run the installer again." }
    }
    docker compose up -d
    if ($LASTEXITCODE -ne 0) { throw "docker compose up failed with exit code $LASTEXITCODE. Run .\ahova-bridge.ps1 doctor." }
} finally {
    Pop-Location
}

Write-Host "Waiting for the local setup page..."
$ready = $false
for ($attempt = 0; $attempt -lt 30 -and -not $ready; $attempt++) {
    try {
        Invoke-WebRequest "$setupUrl/health/live" -UseBasicParsing | Out-Null
        $ready = $true
    } catch {
        Start-Sleep -Seconds 1
    }
}
if (-not $ready) {
    throw "The container started but the local setup page did not become healthy. Run .\ahova-bridge.ps1 doctor."
}

# The setup page is locked with a token that only this machine can read. Passing it in the
# URL fragment keeps it out of request logs and unlocks the page in one step.
$setupToken = ""
Push-Location $installDirectory
try {
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = "SilentlyContinue"
    $setupToken = "$(docker compose exec -T bridge sh -c 'cat ${Bridge__StateDirectory:-/var/lib/ahova-bridge}/setup-token' 2>$null)".Trim()
} catch {
    $setupToken = ""
} finally {
    $ErrorActionPreference = $previousPreference
    Pop-Location
}
# The token is handed to the browser and never printed, so installer output stays safe to share.
Write-Host "Ahova Bridge is running. Its setup page is $setupUrl"
Write-Host "Run .\ahova-bridge.ps1 open to open it unlocked on this computer,"
Write-Host "and .\ahova-bridge.ps1 token to print the setup token (keep it private)."
# Windows runs no local scripts by default. The policy itself is left alone.
if ((Get-ExecutionPolicy) -in @("Restricted", "AllSigned")) {
    Write-Host "If Windows refuses to run the helper, start it like this:"
    Write-Host "powershell -ExecutionPolicy Bypass -File .\ahova-bridge.ps1 open"
}
if ($env:AHOVA_BRIDGE_SKIP_OPEN -ne "true") {
    if ($setupToken -match '^[A-Za-z0-9-]+$') { Start-Process "$setupUrl/#setup-token=$setupToken" }
    else { Start-Process $setupUrl }
}
