param(
    [Parameter(Position=0)][string]$Command = "help",
    [Parameter(Position=1)][string]$Option = "",
    [Parameter(Position=2)][string]$Extra = ""
)
$ErrorActionPreference = "Stop"
$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$releaseBase = if ($env:AHOVA_BRIDGE_RELEASE_URL) { $env:AHOVA_BRIDGE_RELEASE_URL } else { "https://github.com/IlyaBaikou/Ahova-Bridge/releases/download" }
$imageRepository = "ghcr.io/ilyabaikou/ahova-bridge"

# Native commands do not raise PowerShell errors: a failed docker call must stop the script
# before anything that depends on it (a new pin, a replaced helper) is treated as done.
function Invoke-AhovaBridgeDocker {
    docker @args
    if ($LASTEXITCODE -ne 0) { throw "docker $($args -join ' ') failed with exit code $LASTEXITCODE." }
}

# The setup page only unlocks with a token stored in Bridge's owner-only state volume.
function Get-AhovaBridgeSetupToken {
    $token = ""
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = "SilentlyContinue"
        $token = "$(docker compose exec -T bridge sh -c 'cat ${Bridge__StateDirectory:-/var/lib/ahova-bridge}/setup-token' 2>$null)".Trim()
    } catch {
        $token = ""
    } finally {
        $ErrorActionPreference = $previousPreference
    }
    if ($token -match '^[A-Za-z0-9-]+$') { return $token }
    return ""
}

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

# Forward slashes work in Docker Desktop and leave nothing to escape; a trailing separator
# would escape the closing quote. The root of a disk keeps its own.
function ConvertTo-AhovaBridgeMountPath([string]$Path) {
    $full = [System.IO.Path]::GetFullPath($Path).Replace("\", "/")
    if ($full.Length -gt 3) { $full = $full.TrimEnd("/") }
    return $full
}

Push-Location $scriptDirectory
try {
    switch ($Command) {
        "open" {
            $setupUrl = "http://127.0.0.1:7433"
            $setupToken = Get-AhovaBridgeSetupToken
            if ($setupToken) { $setupUrl = "$setupUrl/#setup-token=$setupToken" }
            Start-Process $setupUrl
        }
        "token" {
            if ($Option -eq "--rotate") {
                Invoke-AhovaBridgeDocker compose exec -T bridge sh -c 'rm -f ${Bridge__StateDirectory:-/var/lib/ahova-bridge}/setup-token'
                Invoke-AhovaBridgeDocker compose restart bridge
                for ($attempt = 0; $attempt -lt 30 -and -not (Get-AhovaBridgeSetupToken); $attempt++) { Start-Sleep -Seconds 1 }
            }
            $setupToken = Get-AhovaBridgeSetupToken
            if (-not $setupToken) { throw "No setup token yet. Start Bridge with .\ahova-bridge.ps1 start and try again." }
            Write-Output $setupToken
        }
        "storage" {
            if (-not $Option) { throw "Usage: .\ahova-bridge.ps1 storage D:\Family\Ahova" }
            $storagePath = ConvertTo-AhovaBridgeMountPath $Option
            New-Item -ItemType Directory -Force -Path $storagePath | Out-Null
            $envPath = Join-Path $scriptDirectory ".env"
            $current = if (Test-Path $envPath) { @(Get-Content $envPath -Encoding UTF8) } else { @() }
            $previousPath = "$($current | Where-Object { $_ -match '^BRIDGE_STORAGE_HOST_PATH=' } | Select-Object -Last 1)" -replace '^BRIDGE_STORAGE_HOST_PATH=', ''
            $previousPath = $previousPath.Trim("'", '"').Replace("\'", "'")
            if (-not $previousPath) { $previousPath = "./family-files" }
            if (-not [System.IO.Path]::IsPathRooted($previousPath)) { $previousPath = Join-Path $scriptDirectory $previousPath }
            $lines = $current | Where-Object { $_ -notmatch '^BRIDGE_STORAGE_HOST_PATH=' }
            $escapedPath = $storagePath.Replace("'", "\'")
            $updatedLines = @($lines) + "BRIDGE_STORAGE_HOST_PATH='$escapedPath'"
            [System.IO.File]::WriteAllLines($envPath, $updatedLines,
                [System.Text.UTF8Encoding]::new($false))
            # Bridge remembers the identity of the folder it was given and refuses a different
            # one, so a missing disk is never mistaken for an empty archive. Choosing another
            # folder here is the one case where that memory must be renewed.
            if ((ConvertTo-AhovaBridgeMountPath $previousPath) -ne $storagePath) {
                Invoke-AhovaBridgeDocker compose stop bridge
                Invoke-AhovaBridgeDocker compose run --rm --no-deps -T --entrypoint sh bridge -c 'rm -f ${Bridge__StateDirectory:-/var/lib/ahova-bridge}/storage-mount-*.id'
            }
            Invoke-AhovaBridgeDocker compose up -d --force-recreate bridge
            Write-Host "Family storage folder: $storagePath"
            Write-Host "Bridge restarted. Open the setup page and select Save and test."
        }
        "status" { docker compose ps bridge }
        "logs" { docker compose logs --tail $(if ($Option) { $Option } else { "100" }) bridge }
        "start" { Invoke-AhovaBridgeDocker compose up -d }
        "stop" { Invoke-AhovaBridgeDocker compose stop bridge }
        "restart" { Invoke-AhovaBridgeDocker compose restart bridge }
        "update" {
            # Moves to a published release whose operator archive matches its SHA-256, then pins
            # the container image of that release. It never follows a mutable "latest" tag.
            $allowUnprotected = @($Option, $Extra) -contains "--allow-unprotected"
            $requested = @($Option, $Extra) | Where-Object { $_ -and $_ -ne "--allow-unprotected" } | Select-Object -First 1
            if ($requested -and "$requested".StartsWith("-")) { throw "Unknown update option $requested." }
            $version = if ($requested) { $requested } else { $env:AHOVA_BRIDGE_VERSION }
            if (-not $version) {
                $release = Invoke-RestMethod "https://api.github.com/repos/IlyaBaikou/Ahova-Bridge/releases/latest" -Headers @{ Accept = "application/vnd.github+json" }
                $version = $release.tag_name
                if (-not $version) { throw "Could not determine the latest stable release. Run .\ahova-bridge.ps1 update v0.2.0 with the tag you want." }
            }
            if ($version -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$') {
                throw "`"$version`" is not a release tag such as v0.2.0."
            }
            $downloadDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "ahova-bridge-update-$([System.Guid]::NewGuid().ToString('N'))"
            New-Item -ItemType Directory -Force -Path $downloadDirectory | Out-Null
            try {
                Get-AhovaBridgeRelease $version $downloadDirectory
                $image = Get-AhovaBridgeImage $version $downloadDirectory
                $source = Join-Path $downloadDirectory "ahova-bridge"
                # release.env first shipped with the release that locks the setup page behind the
                # setup token. Anything older serves that page to every local process without it.
                if (-not (Test-Path (Join-Path $source "release.env")) -and -not $allowUnprotected) {
                    throw "Release $version predates the setup token: its setup page is open to any local program. Nothing was changed. To install it anyway, run .\ahova-bridge.ps1 update $version --allow-unprotected"
                }
                # Keep what is about to be replaced, so a failed start can be undone and local
                # edits to compose.yaml are not lost.
                $composePath = Join-Path $scriptDirectory "compose.yaml"
                $envPath = Join-Path $scriptDirectory ".env"
                $previousCompose = Join-Path $downloadDirectory "previous.compose.yaml"
                $previousEnv = Join-Path $downloadDirectory "previous.env"
                if (Test-Path $envPath) { Copy-Item $envPath $previousEnv -Force }
                if (Test-Path $composePath) {
                    Copy-Item $composePath $previousCompose -Force
                    if ((Get-FileHash $composePath).Hash -ne (Get-FileHash (Join-Path $source "compose.yaml")).Hash) {
                        # Each replaced copy gets its own name, so an earlier backup is never
                        # overwritten; the five newest are kept.
                        $backupName = "compose.yaml.bak-$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))"
                        while (Test-Path (Join-Path $scriptDirectory $backupName)) { $backupName += "x" }
                        Copy-Item $composePath (Join-Path $scriptDirectory $backupName) -Force
                        Get-ChildItem $scriptDirectory -Filter "compose.yaml.bak-*" |
                            Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip 5 |
                            Remove-Item -Force -ErrorAction SilentlyContinue
                        Write-Warning "compose.yaml differs from release $version and will be replaced. Your copy was saved as $backupName; re-apply any local changes from it."
                    }
                }
                Copy-Item (Join-Path $source "compose.yaml") $composePath -Force
                Copy-Item (Join-Path $source ".env.example") (Join-Path $scriptDirectory ".env.example") -Force
                Set-AhovaBridgeEnv $envPath "AHOVA_BRIDGE_VERSION" $version
                Set-AhovaBridgeEnv $envPath "AHOVA_BRIDGE_IMAGE" $image
                Write-Host "Pinned container image $image"
                try {
                    Invoke-AhovaBridgeDocker compose pull
                    Invoke-AhovaBridgeDocker compose up -d --wait --wait-timeout 120
                } catch {
                    if (Test-Path $previousEnv) { Copy-Item $previousEnv $envPath -Force }
                    if (Test-Path $previousCompose) { Copy-Item $previousCompose $composePath -Force }
                    throw "Release $version could not be pulled or started. The previous pin, compose.yaml and helper were restored; run .\ahova-bridge.ps1 start to return to the previous release. ($_)"
                }
                Write-Host "Updated to $version. Run doctor after the first heartbeat."
                # Releases older than the verified updater keep the current helper so a rollback
                # cannot remove verification. PowerShell has already parsed this file.
                if (Test-Path (Join-Path $source "release.env")) {
                    Copy-Item (Join-Path $source "ahova-bridge.ps1") $MyInvocation.MyCommand.Path -Force
                }
            } finally {
                Remove-Item $downloadDirectory -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        "backup" {
            $backupDirectory = if ($Option) { $Option } else { Join-Path $scriptDirectory "backups" }
            $backupDirectory = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($scriptDirectory, $backupDirectory))
            New-Item -ItemType Directory -Force -Path $backupDirectory | Out-Null
            $backupName = "ahova-bridge-state-$((Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')).tgz"
            Invoke-AhovaBridgeDocker compose stop bridge
            try {
                Invoke-AhovaBridgeDocker compose run --rm --no-deps -v "${backupDirectory}:/backup" --entrypoint sh bridge -c "tar -czf /backup/$backupName -C /var/lib/ahova-bridge ."
            } finally {
                docker compose start bridge
            }
            Write-Host "Created $(Join-Path $backupDirectory $backupName)"
            Write-Host "This archive contains the installation credential. Store it privately."
        }
        "doctor" {
            Invoke-AhovaBridgeDocker compose version | Out-Null
            Invoke-AhovaBridgeDocker compose config --quiet
            Write-Host "OK: Docker and configuration"
            docker compose ps bridge
            Invoke-WebRequest "http://127.0.0.1:7433/health/live" -UseBasicParsing | Out-Null
            Write-Host "OK: Bridge process is healthy"
            try {
                Invoke-WebRequest "http://127.0.0.1:7433/health/ready" -UseBasicParsing | Out-Null
                Write-Host "OK: Pairing, Ahova contact, and enabled capabilities are ready"
            } catch {
                Write-Host "ATTENTION: Setup is incomplete or a capability needs attention. Open the local page."
            }
        }
        "uninstall" {
            if ($Option -eq "--purge-local-state") {
                $confirmation = Read-Host "Type PURGE to remove the local pairing credential and receipts"
                if ($confirmation -ne "PURGE") { throw "Cancelled." }
                Invoke-AhovaBridgeDocker compose down --volumes
                Write-Host "Container and Bridge state removed. Family files were kept."
            } else {
                Invoke-AhovaBridgeDocker compose down
                Write-Host "Container removed. Bridge state and family files were kept."
            }
        }
        default {
            Write-Host "Usage: .\ahova-bridge.ps1 <open|token|doctor|storage|status|logs|start|stop|restart|update|backup|uninstall>"
            Write-Host "open unlocks the setup page; token prints the setup token (--rotate replaces it)."
            Write-Host "update moves to the latest verified release, or to the release tag you name."
            Write-Host "A release from before the setup token needs: update <tag> --allow-unprotected"
            Write-Host "Use uninstall --purge-local-state only after revoking Bridge in Ahova."
        }
    }
} finally {
    Pop-Location
}
