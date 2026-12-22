# Operations and recovery

Ahova Bridge makes only outbound connections. Do not expose the wizard, local model, or mounted NAS
service to the public internet as part of an operations workaround.

## Setup access

The wizard, status, diagnostics, configuration, and pairing endpoints require the setup token
(`./ahova-bridge token`). The token stays valid until `./ahova-bridge token --rotate`; it is never
written to container logs. The browser exchanges it for a session that lasts eight hours or until
Bridge restarts and is forgotten when the tab closes. Publish the port on loopback only: `127.0.0.1:7433:7433` in Compose or
`docker run -p 127.0.0.1:7433:7433`. NAS container managers often default to all interfaces; change the
host address there. If a request reaches setup from an address that is neither this machine nor the
container gateway, Bridge logs a warning and the wizard shows one. Docker Desktop and userland proxies
hide the real client address, so the absence of that warning is not proof of a loopback-only binding.
Rotate the token with `./ahova-bridge token --rotate` if it may have been seen.

## Health model

- `/health/live` proves the process can answer locally. It is suitable for container restart policy.
- `/health/ready` additionally requires pairing, a working control-plane connection, and healthy
  enabled capabilities. It is unavailable during first-time setup and after the worker observes a
  connection failure, including revoked access. `/api/v1/setup/verify` uses the same readiness rule.
  `lastControlPlaneContactAt` is historical evidence, not proof of a current connection;
  `controlPlaneConnected` is restored only by a successful worker request. A rejected local job
  does not itself disconnect the control plane. Readiness is observed at worker requests, so a
  revocation is reflected after the next request, not at the instant the owner revokes access.
- `/api/v1/diagnostics` is loopback-only and content-redacted. Capture it before restart when practical.

## Change the mounted family folder

Do not edit Compose or `.env` by hand for the normal path. From the installation folder run:

```bash
./ahova-bridge storage /mnt/family/ahova
```

On Windows use `.\ahova-bridge.ps1 storage "D:\Family\Ahova"`. The helper recreates only the Bridge
container; it does not copy, move, or delete existing family originals.

Choosing a different folder also renews the folder identity Bridge remembers. Without the helper a
changed path is refused as `storage-mount-changed`, exactly as if a disk had disappeared.

On Linux the container works as its own unprivileged user with id `10001`, not as you. The
helper checks that this user can write to the folder and otherwise prints the command that gives the
folder to it, `sudo chown 10001 "<folder>"`. For an NFS or SMB share, allow that user id in the export
or mount options (for example `uid=10001` for CIFS). Docker Desktop on macOS and Windows needs nothing.

Return to the local wizard and
select **Save and test** before switching the active destination in Ahova.

## Backup

Back up the family storage mount, WebDAV service, or S3 bucket with the storage platform's snapshot or
versioning facility. Separately
back up the small Docker state volume with the helper:

```bash
./ahova-bridge backup
```

The helper stops Bridge for a moment, writes `backups/ahova-bridge-state-<time>.tgz` readable only by
you, and starts Bridge again. Name another folder as the second argument if you need one.

The archive is not encrypted and contains a credential. Store it encrypted with access restricted to the family operator.
Do not attach it to support requests.

## Restore

Restore onto a trusted host with Bridge stopped. Use an empty replacement volume, restore the archive,
start Bridge, and verify the local wizard and readiness endpoint. Also restore or mount the exact family
storage volume with its `.ahova-bridge-mount-id` marker. A missing or changed marker must fail closed.

If Ahova reports that the installation was revoked, discard the restored Bridge state and pair a new
installation. Do not restore an old credential over a newer active installation.

## Common incidents

- `control-plane-unavailable`: verify outbound HTTPS, system time, DNS, and the configured Ahova URL.
- AI unavailable: verify the local endpoint from the Docker host and confirm the chosen model is still
  installed. Bridge answers with the model you chose, whatever name a job carries, and never falls back
  to paid managed AI. `local-ai-output-truncated` means the model needed more room for its answer than a
  job allows: choose a model that answers more briefly.
- Storage unavailable: for mounted storage, verify the host mount and identity marker before restarting.
  Never recreate the marker manually to force a mount healthy. For WebDAV or S3, verify TLS, system time,
  the dedicated credential, bucket/folder permission, endpoint health, and capacity without copying a
  production secret into diagnostics.
- Pending receipt count grows: keep the state volume, restore control-plane access, and allow Bridge to
  replay completion safely. Only a finished local model answer has a receipt. Ahova hands an unanswered job out again after about thirty seconds, and
  Bridge answers it from the receipt without repeating the work. Receipts older than the configured
  retention period are removed because the corresponding bounded lease is no longer executable.
  File jobs have none: a repeated write finds its own identical file and a repeated delete finds nothing,
  so both are simply done again. A receipt that holds local model output is erased ten minutes after it was written, at the next five-minute sweep (so within about
  fifteen minutes).
- Disk full: stop Bridge, free capacity outside the mounted family content, verify the mount, then start
  again. Do not delete credential or receipt files selectively.

## Upgrade and rollback

Back up state, then run `./ahova-bridge update` (latest stable) or `./ahova-bridge update <tag>`. The
helper verifies the release archive's SHA-256, pins the release's image tag and digest in `.env`, pulls
exactly that image, and recreates the container; a failed verification leaves the current pin untouched.
If the image cannot be pulled or started, the previous pin, `compose.yaml`, and helper are restored.
`update` replaces `compose.yaml` with the release's file; when yours differs it is saved first as
`compose.yaml.bak-<time>` (the five newest are kept) and the helper says so — re-apply local changes from that copy.
Then check readiness. To roll back, name the previous tag. A release from before the setup token leaves
the setup page open to every local program, so `update` refuses it unless you add
`--allow-unprotected`. Roll back the image without rolling back state unless the release
notes explicitly require it. Never cross a major protocol version without its migration guide.
