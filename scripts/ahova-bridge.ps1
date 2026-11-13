param(
    [Parameter(Position=0)][string]$Command = "help",
    [Parameter(Position=1)][string]$Option = ""
)
$ErrorActionPreference = "Stop"
$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$releaseBase = if ($env:AHOVA_BRIDGE_RELEASE_URL) { $env:AHOVA_BRIDGE_RELEASE_URL } else { "https://github.com/IlyaBaikou/Ahova-Bridge/releases/download" }
$imageRepository = "ghcr.io/ilyabaikou/ahova-bridge"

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
    $lines = if (Test-Path $Path) { @(Get-Content $Path | Where-Object { $_ -notmatch "^$([regex]::Escape($Key))=" }) } else { @() }
    [System.IO.File]::WriteAllLines($Path, [string[]](@($lines) + "$Key=$Value"),
        [System.Text.UTF8Encoding]::new($false))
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
                docker compose exec -T bridge sh -c 'rm -f ${Bridge__StateDirectory:-/var/lib/ahova-bridge}/setup-token'
                docker compose restart bridge
                for ($attempt = 0; $attempt -lt 30 -and -not (Get-AhovaBridgeSetupToken); $attempt++) { Start-Sleep -Seconds 1 }
            }
            $setupToken = Get-AhovaBridgeSetupToken
            if (-not $setupToken) { throw "No setup token yet. Start Bridge with .\ahova-bridge.ps1 start, or read it from .\ahova-bridge.ps1 logs." }
            Write-Output $setupToken
        }
        "storage" {
            if (-not $Option) { throw "Usage: .\ahova-bridge.ps1 storage D:\Family\Ahova" }
            $storagePath = [System.IO.Path]::GetFullPath($Option)
            New-Item -ItemType Directory -Force -Path $storagePath | Out-Null
            $envPath = Join-Path $scriptDirectory ".env"
            $lines = if (Test-Path $envPath) { Get-Content $envPath | Where-Object { $_ -notmatch '^BRIDGE_STORAGE_HOST_PATH=' } } else { @() }
            $escapedPath = $storagePath.Replace("'", "\'")
            $updatedLines = @($lines) + "BRIDGE_STORAGE_HOST_PATH='$escapedPath'"
            [System.IO.File]::WriteAllLines($envPath, $updatedLines,
                [System.Text.UTF8Encoding]::new($false))
            docker compose up -d --force-recreate bridge
            Write-Host "Family storage folder: $storagePath"
            Write-Host "Bridge restarted. Open the setup page and select Save and test."
        }
        "status" { docker compose ps bridge }
        "logs" { docker compose logs --tail $(if ($Option) { $Option } else { "100" }) bridge }
        "start" { docker compose up -d }
        "stop" { docker compose stop bridge }
        "restart" { docker compose restart bridge }
        "update" {
            # Moves to a published release whose operator archive matches its SHA-256, then pins
            # the container image of that release. It never follows a mutable "latest" tag.
            $version = if ($Option) { $Option } else { $env:AHOVA_BRIDGE_VERSION }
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
                Copy-Item (Join-Path $source "compose.yaml") (Join-Path $scriptDirectory "compose.yaml") -Force
                Copy-Item (Join-Path $source ".env.example") (Join-Path $scriptDirectory ".env.example") -Force
                $envPath = Join-Path $scriptDirectory ".env"
                Set-AhovaBridgeEnv $envPath "AHOVA_BRIDGE_VERSION" $version
                Set-AhovaBridgeEnv $envPath "AHOVA_BRIDGE_IMAGE" $image
                Write-Host "Pinned container image $image"
                docker compose pull
                docker compose up -d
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
            New-Item -ItemType Directory -Force -Path $backupDirectory | Out-Null
            $backupName = "ahova-bridge-state-$((Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')).tgz"
            docker compose stop bridge
            try {
                docker compose run --rm --no-deps -v "${backupDirectory}:/backup" --entrypoint sh bridge -c "tar -czf /backup/$backupName -C /var/lib/ahova-bridge ."
            } finally {
                docker compose start bridge
            }
            Write-Host "Created $(Join-Path $backupDirectory $backupName)"
            Write-Host "This archive contains the installation credential. Store it privately."
        }
        "doctor" {
            docker compose version | Out-Null
            docker compose config --quiet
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
                docker compose down --volumes
                Write-Host "Container and Bridge state removed. Family files were kept."
            } else {
                docker compose down
                Write-Host "Container removed. Bridge state and family files were kept."
            }
        }
        default {
            Write-Host "Usage: .\ahova-bridge.ps1 <open|token|doctor|storage|status|logs|start|stop|restart|update|backup|uninstall>"
            Write-Host "open unlocks the setup page; token prints the setup token (--rotate replaces it)."
            Write-Host "update moves to the latest verified release, or to the release tag you name."
            Write-Host "Use uninstall --purge-local-state only after revoking Bridge in Ahova."
        }
    }
} finally {
    Pop-Location
}
