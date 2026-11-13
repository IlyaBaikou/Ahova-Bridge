# Security policy

Do not open a public issue for a suspected vulnerability, leaked credential, authentication bypass, or
household-data exposure. Until a dedicated security address is published, use GitHub private
vulnerability reporting for this repository.

Never include pairing codes, installation credentials, access tokens, prompts, file contents, private
filenames, provider payloads, or production endpoints in a report.

During public preview, the current minor release receives security fixes. A critical fix may also be
backported to the immediately previous minor for 30 days after the new minor ships. `latest` always
points to the newest stable tag; preview and release-candidate tags never move `latest`.

Published images include registry provenance and an SBOM, and each release's operator archive carries a
SHA-256 checksum and a build-provenance attestation. The installer and `ahova-bridge update` verify the
archive checksum and pin the immutable image digest recorded in that archive; they do not run the
mutable `latest` tag. A hand-made Compose setup should set `AHOVA_BRIDGE_IMAGE` to a release digest.
