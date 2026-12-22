# Running Bridge

Bridge is designed to require little routine attention. Use the helper installed beside `compose.yaml`.

## Everyday commands

| macOS / Linux | Windows | Purpose |
| --- | --- | --- |
| `./ahova-bridge open` | `.\ahova-bridge.ps1 open` | open the local setup and status page, already unlocked |
| `./ahova-bridge token` | `.\ahova-bridge.ps1 token` | print the setup token; `--rotate` replaces it |
| `./ahova-bridge doctor` | `.\ahova-bridge.ps1 doctor` | verify configuration and readiness |
| `./ahova-bridge update` | `.\ahova-bridge.ps1 update` | move to the latest verified release and recreate Bridge |
| `./ahova-bridge backup` | `.\ahova-bridge.ps1 backup` | back up credentials and crash-safe state |
| `./ahova-bridge logs 100` | `.\ahova-bridge.ps1 logs 100` | show recent content-redacted logs |
| `./ahova-bridge restart` | `.\ahova-bridge.ps1 restart` | restart the container |
| `./ahova-bridge uninstall` | `.\ahova-bridge.ps1 uninstall` | remove the container but keep state and files |

## Health model

- `/health/live` proves the process answers locally.
- `/health/ready` additionally requires pairing, recent Ahova contact, and healthy enabled capabilities.
  It reports the worker's latest observation and never contacts WebDAV or S3 on request.
- The local wizard gives the most actionable readiness explanation.
- `./ahova-bridge doctor` checks Docker, Compose, process health, and readiness together.

First-time setup and a temporarily unavailable model or NAS correctly make readiness unavailable.

## Update

Review the [latest release](https://github.com/IlyaBaikou/Ahova-Bridge/releases/latest), then run:

```bash
./ahova-bridge update
./ahova-bridge doctor
```

`update` downloads the newest stable release, checks its archive against the published SHA-256, writes
that release's image tag and digest to `.env`, and recreates Bridge. If verification fails, nothing
changes. Name a tag to choose the release yourself: `./ahova-bridge update v0.2.0`. Bridge never runs the
mutable `latest` image after a verified install or update.

## Back up Bridge state

```bash
./ahova-bridge backup
```

The helper briefly stops Bridge and creates an archive only you can read. It is not encrypted and contains the installation credential
and job receipts, so store it encrypted with access restricted to the family operator.

This archive does not back up mounted, WebDAV, or S3 originals. Back those up with the provider's native
snapshot or versioning tools.

## Restore or move to another machine

1. Stop Bridge on the old machine.
2. Back up state and the storage destination separately.
3. Prepare an empty replacement state volume on the trusted target machine.
4. Restore the state archive while Bridge is stopped.
5. Mount or reconnect the exact family storage with its identity marker.
6. Start Bridge and run `doctor`.
7. Verify recent contact in Ahova before retiring the old host.

Never run two copies of the same restored installation concurrently. If Ahova reports that it was
revoked, discard the restored credential and pair a new installation.

## Change the mounted family folder

```bash
./ahova-bridge storage /new/family/folder
```

On Windows use `.\ahova-bridge.ps1 storage "D:\New\Family\Folder"`. Return to the wizard and select
**Save and test** before switching the active destination in Ahova.

Choosing a different folder also renews the folder identity Bridge remembers. Without the helper a
changed path is refused as `storage-mount-changed`, exactly as if a disk had disappeared.

## Unpair or uninstall

Unpair in the local wizard or Ahova before moving Bridge to another family. Normal uninstall keeps the
state volume and family files:

```bash
./ahova-bridge uninstall
```

`uninstall --purge-local-state` removes the credential volume only after explicit `PURGE` confirmation.
It still keeps the mounted family folder. Purge only after revoking Bridge in Ahova.

## Release rollback

Run `./ahova-bridge update <previous tag>` and then `doctor`; the helper verifies and pins that release.
`update` saves a `compose.yaml` you edited as `compose.yaml.bak-<time>` before replacing it (the five newest copies are kept), and restores the
previous release if the new image cannot be pulled or started. It refuses a release from before the
setup token unless you add `--allow-unprotected`, because that release leaves the setup page open to
every program on the computer. Do not roll back state unless the
release notes explicitly require it. Never cross a major protocol version without its migration guide.
