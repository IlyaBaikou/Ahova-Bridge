# Threat model

## Protected assets

- the installation credential and short-lived access token;
- minimal job payloads and returned proposals;
- mounted local/NAS content and scoped WebDAV or S3 credentials when storage is enabled;
- Workspace and installation identifiers;
- the integrity of capability, health, completion, and update reports.

## Trust boundaries

The Ahova control plane is responsible for current User, Owner, Membership, and Workspace authorization.
Bridge is user-operated and may be stale, misconfigured, offline, or compromised. Ollama, LM Studio,
models, mounted storage, WebDAV/S3 services, and model output are untrusted dependencies.

## Required controls

- outbound HTTPS only; no internet-facing Bridge, Ollama, LM Studio, or NAS listener;
- single-use short-lived pairing code and revocable per-installation credential;
- owner-only state storage and content-redacted logs;
- independently enabled AI and storage capabilities;
- bounded leased jobs with idempotent completion and replay rejection;
- minimum job context and no unrestricted Workspace export;
- typed result validation in the Ahova control plane;
- mounted-root allowlist and traversal/symlink escape rejection for storage;
- normalized relative object keys, configured-prefix confinement, bounded payloads, authenticated
  requests, and no credential-bearing URLs for WebDAV/S3 storage;
- persistent mount identity validation so a missing or replaced disk fails closed;
- reserved Bridge metadata paths that control-plane jobs cannot read, overwrite, or delete;
- a per-installation setup token, stored owner-only in Bridge state and delivered through the
  operator's own shell (installer, `ahova-bridge open`/`token`), is required before the wizard issues
  a session; a loopback Host header alone grants nothing, because any local process, and any LAN
  client of a port published beyond loopback, can send one. The token is persistent — it stays valid
  until `ahova-bridge token --rotate` — so it is never written to logs or installer output, and the
  browser keeps only the session it was exchanged for: valid for eight hours or until Bridge
  restarts, held in the tab's session storage, gone when the tab closes;
- the installation credential is bound to the Ahova service address that paired it; the wizard
  refuses to change that address while paired, and a changed environment or settings file makes
  Bridge stop rather than send the secret to the new host. A credential paired by an earlier
  version recorded no address; it is bound to the address configured at its first start on this
  version, before the secret is used, so an address changed before that upgrade is not detected;
- the session nonce is required for every wizard mutation and for status and diagnostics; loopback-only
  Docker port binding remains the documented deployment, and reaching setup from a non-local address
  raises a best-effort warning;
- saved WebDAV/S3 secrets are reused only for the same provider, endpoint, and account; any other
  change requires the secret again, so configuration access cannot redirect a saved credential;
- unauthenticated health endpoints never start credentialed outbound requests; they report the
  worker's last observation;
- the wizard is served with a hash-based Content-Security-Policy, `frame-ancestors 'none'`, and
  `nosniff`;
- crash-safe local job receipts so a failed completion request cannot repeat a write or model call;
  read and inspect results are never written to a receipt, a receipt holding model output is erased
  ten minutes after it was written (the sweep runs every five minutes, so within about fifteen),
  and write/delete receipts hold only a path, size, and checksum;
- a repeated write of identical bytes reports the stored file instead of failing, so a lost completion
  cannot strand a family file without a record; different bytes at the same path are still refused;
- the Ahova control plane relays job content only while a job is in flight: it erases a payload when the
  job ends and a result when it is collected, and hands an unanswered job out again after a short lease;
- job-expiry cancellation propagated into local AI and storage work;
- unexpected model, storage, or job input fails that one job with a safe code and never stops the
  worker; model and WebDAV/S3 responses are read with hard size limits rather than buffered whole;
- local unpair revokes the server installation before erasing its credential; an unavailable control
  plane leaves the credential in place unless the operator explicitly confirms a local-only reset, which
  is shown with a required follow-up server-revocation warning;
- loopback Host and Origin checks on the wizard, configuration, diagnostics, pairing, and status surface;
- installation/job replay detection binds an idempotency receipt to capability and payload fingerprint;
- diagnostic output is content-redacted and excludes paths, models, endpoints, tokens, and job payloads;
- saved remote-storage secrets are owner-readable, never returned by the setup API after saving, and
  never emitted by health or diagnostics;
- release operator archives with a published SHA-256 that the installer and `ahova-bridge update`
  verify before changing anything, failing closed; the container image pinned by digest per release;
  image and archive build-provenance attestations and an SBOM; compatibility checks and manual rollback;
- no automatic paid-cloud fallback and no managed Smart Action charge for local AI.

## Known limits

- The one-line installer is itself fetched from this repository over HTTPS, and the checksum it checks
  is published in the same GitHub release as the archive. Verification detects corruption, a swapped
  asset, and drift between the installed files and the pinned image; it does not defend against a
  compromised repository, release, or maintainer account. Operators who need that can supply
  `AHOVA_BRIDGE_SHA256` from an independent channel or verify the attestation with `gh attestation
  verify` before installing. Release archives are not separately signed with an offline key.
- Helper scripts installed before verified updates existed still run `docker compose pull` against
  `latest` until they are replaced by reinstalling.
- The setup token protects against other LAN devices, cross-origin or DNS-rebinding browser
  requests, and local programs that cannot read Bridge's state. It does not protect against someone
  who can read the state volume or run `docker` on the host, or who controls the operator's browser
  profile while a session is open; such a party already controls the installation.
- Protection from other local users of a shared computer is partial. On macOS and Linux the helper
  hands the token to the browser through a private file that is removed after twenty seconds, so
  it does not appear in the process list. On Windows it is passed as a browser argument, which
  administrators and the same user's processes can read, and a browser may record the opened
  address before the page removes the token from it. On a shared machine, paste the token from
  `ahova-bridge token` instead and rotate it if it may have been seen.
- `ahova-bridge update <tag>` refuses a release from before the setup token unless
  `--allow-unprotected` is given, and the installers refuse such a tag in `AHOVA_BRIDGE_VERSION` unless
  `AHOVA_BRIDGE_ALLOW_UNPROTECTED=true` is set; installing one deliberately removes this protection.
  An installer run without a version installs the latest stable release whatever it is, with a
  warning if that release still predates the setup token.
- Exposure detection relies on the client address seen inside the container and is blind behind Docker
  Desktop or a userland proxy.

## Explicit non-goals

Bridge is not a self-hosted Ahova backend, VPN, remote shell, generic webhook runner, arbitrary agent,
home-automation controller, or general chat server.
