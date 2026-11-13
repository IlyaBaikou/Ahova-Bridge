# Public release checklist

- CI formatting, tests, and container build are green.
- HomeOS control-plane compatibility tests are green for the advertised protocol.
- The image builds for `linux/amd64` and `linux/arm64`.
- macOS/Linux and Windows installers produce a clean local folder, preserve an existing `.env`, and
  open only the loopback setup page.
- The release contains the operator archive and matching SHA-256 checksum; the archive's `release.env`
  names the published image digest; `sh scripts/test-install.sh` is green.
- A clean install and `ahova-bridge update` from the previous release both end with
  `AHOVA_BRIDGE_IMAGE=...@sha256:<published digest>` in `.env`, and a modified archive is refused.
- Container logs and installer output (success and failure) contain no setup token; a reloaded tab
  stays unlocked and a new tab asks again.
- `update` to a tag from before the setup token is refused without `--allow-unprotected`, and an edited
  `compose.yaml` is saved as `compose.yaml.bak-<time>` (the five newest are kept). The installers refuse
  such a tag too unless `AHOVA_BRIDGE_ALLOW_UNPROTECTED=true` is set.
- The setup page asks for the setup token in a fresh browser profile and unlocks through
  `ahova-bridge open`.
- The release tag is semantic, immutable, and created from reviewed `main`.
- Registry provenance and SBOM attestations exist for the published digest.
- A clean machine completes setup, pairing, AI-only, storage-only, and combined smoke tests.
- The four-step wizard hides irrelevant credentials, rejects an empty capability choice, reports an
  actionable failure for every enabled service, and downloads content-redacted diagnostics.
- Revocation, control-plane outage, local-model outage, replaced mount, disk-full, and restart recovery
  have been exercised without content-bearing logs.
- Upgrade from the previous supported minor and rollback to it preserve state.
- README system requirements, 5 MB preview relay limit, support policy, and security-reporting route are
  current.
- The Ahova website links to the tagged release or repository, not an unpublished local artifact.
