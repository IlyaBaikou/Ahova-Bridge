#!/usr/bin/env sh
# Exercises scripts/install.sh and `ahova-bridge update` against synthetic local releases with
# stubbed docker. No network, registry, or real container is involved.
set -eu

repository=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
work=$(mktemp -d "${TMPDIR:-/tmp}/ahova-bridge-install-test.XXXXXX")
trap 'rm -rf "$work"' EXIT
trap 'exit 130' INT TERM
real_curl=$(command -v curl)
digest="sha256:$(printf 'a%.0s' 1 2 3 4 5 6 7 8)$(printf 'b%.0s' 1 2 3 4 5 6 7 8)$(printf 'c%.0s' 1 2 3 4 5 6 7 8)$(printf 'd%.0s' 1 2 3 4 5 6 7 8)$(printf 'e%.0s' 1 2 3 4 5 6 7 8)$(printf 'f%.0s' 1 2 3 4 5 6 7 8)$(printf '0%.0s' 1 2 3 4 5 6 7 8)$(printf '1%.0s' 1 2 3 4 5 6 7 8)"

pass() { printf 'ok   %s\n' "$*"; }
die() { printf 'FAIL %s\n' "$*" >&2; exit 1; }

sha256_of() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d ' ' -f 1
  else shasum -a 256 "$1" | cut -d ' ' -f 1
  fi
}

# make_release <version> <with-release-env:true|false>
make_release() {
  release="$work/releases/$1"
  mkdir -p "$release" "$work/stage/ahova-bridge"
  rm -f "$work/stage/ahova-bridge/release.env"
  cp "$repository/compose.yaml" "$repository/.env.example" "$work/stage/ahova-bridge/"
  cp "$repository/scripts/install.sh" "$repository/scripts/install.ps1" \
    "$repository/scripts/ahova-bridge.sh" "$repository/scripts/ahova-bridge.ps1" \
    "$work/stage/ahova-bridge/"
  if [ "$2" = "true" ]; then
    printf 'AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:%s@%s\n' "${1#v}" "$digest" \
      > "$work/stage/ahova-bridge/release.env"
  fi
  tar -czf "$release/ahova-bridge-$1.tar.gz" -C "$work/stage" ahova-bridge
  printf '%s  %s\n' "$(sha256_of "$release/ahova-bridge-$1.tar.gz")" "ahova-bridge-$1.tar.gz" \
    > "$release/ahova-bridge-$1.sha256"
}

mkdir -p "$work/bin"
cat > "$work/bin/docker" <<'STUB'
#!/usr/bin/env sh
printf '%s\n' "$*" >> "$AHOVA_TEST_DOCKER_LOG"
case "$*" in
  *"--entrypoint tar bridge"*) [ "${AHOVA_TEST_FAIL_BACKUP:-}" != "true" ] || exit 1
    tar -czf - -C "$(dirname -- "$0")" docker ;;
  *"test -w /data/family-files"*) [ "${AHOVA_TEST_UNWRITABLE:-}" != "true" ] || exit 1 ;;
  *"exec -T bridge"*) printf 'TEST-AAAA-BBBB-CCCC-DDDD-EEEE\n' ;;
  *"compose pull"*) [ "${AHOVA_TEST_FAIL_PULL:-}" != "true" ] || exit 1 ;;
  *"compose logs"*) printf 'bridge  | info: The setup page is locked.\n' ;;
esac
exit 0
STUB
# Records what a browser opener is given, and what the file it is handed contains.
cat > "$work/bin/open" <<'STUB'
#!/usr/bin/env sh
printf '%s\n' "$*" >> "$AHOVA_TEST_OPEN_LOG"
[ ! -f "$1" ] || cat "$1" >> "$AHOVA_TEST_OPEN_LOG.page"
exit 0
STUB
printf '#!/usr/bin/env sh\nexit 0\n' > "$work/bin/sleep"
cat > "$work/bin/curl" <<STUB
#!/usr/bin/env sh
case "\$*" in *"/health/live"*) [ "\${AHOVA_TEST_UNHEALTHY:-}" != "true" ] || exit 22; exit 0 ;; esac
exec "$real_curl" "\$@"
STUB
chmod +x "$work/bin/docker" "$work/bin/curl" "$work/bin/open" "$work/bin/sleep"
export AHOVA_TEST_OPEN_LOG="$work/open.log"

run_helper() {
  directory="$1"; shift
  (cd "$directory" && PATH="$work/bin:$PATH" AHOVA_TEST_DOCKER_LOG="$work/docker.log" \
    AHOVA_BRIDGE_RELEASE_URL="file://$work/releases" ./ahova-bridge "$@")
}

run_install() {
  PATH="$work/bin:$PATH" AHOVA_TEST_DOCKER_LOG="$work/docker.log" \
    AHOVA_BRIDGE_RELEASE_URL="file://$work/releases" AHOVA_BRIDGE_SKIP_OPEN=true \
    AHOVA_BRIDGE_INSTALL_DIR="$1" AHOVA_BRIDGE_VERSION="$2" AHOVA_BRIDGE_SHA256="${3:-}" \
    AHOVA_BRIDGE_ALLOW_UNPROTECTED="${4:-false}" \
    sh "$repository/scripts/install.sh"
}

make_release v9.9.9 true
make_release v9.9.8 false
make_release v9.9.7 true
make_release v9.9.10 true

# 1. A verified release installs and pins the release digest without printing the setup token.
output=$(run_install "$work/a" v9.9.9)
[ -x "$work/a/ahova-bridge" ] && [ -f "$work/a/compose.yaml" ] || die "files were not installed"
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.9@$digest" "$work/a/.env" \
  || die "image digest was not pinned"
grep -qx "AHOVA_BRIDGE_VERSION=v9.9.9" "$work/a/.env" || die "version was not recorded"
printf '%s' "$output" | grep -q "TEST-AAAA" && die "installer printed the setup token"
printf '%s' "$output" | grep -q "ahova-bridge open" || die "installer did not explain how to open setup"
grep -q ":latest" "$work/a/.env" && die ".env follows latest"
pass "verified install pins the release image digest"

# 2. A release from before the setup token is not installed by tag without an explicit
#    opt-in; when allowed it pins its own version tag, never latest.
: > "$work/docker.log"
if run_install "$work/b" v9.9.8 >/dev/null 2>"$work/error"; then
  die "installer silently installed a release without the setup token"
fi
grep -q "predates the setup token" "$work/error" || die "unprotected install refusal was not explained"
[ ! -e "$work/b/compose.yaml" ] || die "refused install left files behind"
grep -q "compose up" "$work/docker.log" && die "container started from a refused release"
output=$(run_install "$work/b" v9.9.8 "" true)
printf '%s' "$output" | grep -q "predates the setup token" || die "allowed unprotected install gave no warning"
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.8" "$work/b/.env" \
  || die "legacy release was not pinned to its tag"
pass "release without the setup token needs an explicit opt-in and pins its version tag"

# 3. A modified archive is rejected before anything is installed or started.
printf 'tampered' >> "$work/releases/v9.9.7/ahova-bridge-v9.9.7.tar.gz"
: > "$work/docker.log"
if run_install "$work/c" v9.9.7 >/dev/null 2>"$work/error"; then die "tampered archive installed"; fi
grep -q "Checksum mismatch" "$work/error" || die "no checksum failure was reported"
[ ! -e "$work/c/compose.yaml" ] || die "tampered archive left files behind"
grep -q "compose up" "$work/docker.log" && die "container started from a tampered archive"
pass "tampered archive fails closed"

# 4. A release without a checksum file is refused.
mv "$work/releases/v9.9.9/ahova-bridge-v9.9.9.sha256" "$work/held.sha256"
if run_install "$work/d" v9.9.9 >/dev/null 2>"$work/error"; then die "unverifiable release installed"; fi
[ ! -e "$work/d/compose.yaml" ] || die "unverifiable release left files behind"
mv "$work/held.sha256" "$work/releases/v9.9.9/ahova-bridge-v9.9.9.sha256"
pass "missing checksum fails closed"

# 5. An operator-supplied checksum overrides the published one.
if run_install "$work/e" v9.9.9 "$(printf '0%.0s' $(seq 1 64))" >/dev/null 2>"$work/error"; then
  die "operator-pinned checksum was ignored"
fi
run_install "$work/e" v9.9.9 \
  "$(sha256_of "$work/releases/v9.9.9/ahova-bridge-v9.9.9.tar.gz")" >/dev/null
pass "operator-pinned checksum is enforced"

# 6. Unsafe version strings never reach a URL or path.
if run_install "$work/f" "../v9.9.9" >/dev/null 2>&1; then die "unsafe version accepted"; fi
pass "malformed version is rejected"

# 7. update moves to a verified release, repins, and preserves other settings.
printf "BRIDGE_STORAGE_HOST_PATH='/synthetic/family'\n" >> "$work/a/.env"
(cd "$work/a" && PATH="$work/bin:$PATH" AHOVA_TEST_DOCKER_LOG="$work/docker.log" \
  AHOVA_BRIDGE_RELEASE_URL="file://$work/releases" ./ahova-bridge update v9.9.10 >/dev/null)
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.10@$digest" "$work/a/.env" \
  || die "update did not repin the image"
grep -q "BRIDGE_STORAGE_HOST_PATH='/synthetic/family'" "$work/a/.env" || die "update lost settings"
[ -x "$work/a/ahova-bridge" ] || die "helper is not executable after update"
pass "update repins to the verified release"

# 8. update refuses a modified archive and leaves the current pin alone.
printf 'tampered' >> "$work/releases/v9.9.9/ahova-bridge-v9.9.9.tar.gz"
if (cd "$work/a" && PATH="$work/bin:$PATH" AHOVA_TEST_DOCKER_LOG="$work/docker.log" \
  AHOVA_BRIDGE_RELEASE_URL="file://$work/releases" ./ahova-bridge update v9.9.9 >/dev/null 2>&1); then
  die "update accepted a tampered archive"
fi
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.10@$digest" "$work/a/.env" \
  || die "failed update changed the pin"
pass "update fails closed"

# 9. open and token use the setup token without printing it into docker arguments.
token=$(cd "$work/a" && PATH="$work/bin:$PATH" AHOVA_TEST_DOCKER_LOG="$work/docker.log" \
  ./ahova-bridge token)
[ "$token" = "TEST-AAAA-BBBB-CCCC-DDDD-EEEE" ] || die "token command did not print the token"
grep -q "TEST-AAAA" "$work/docker.log" && die "token leaked into a docker command line"
pass "token command reads the setup token"

# 10. A release from before the setup token is refused unless explicitly allowed.
if run_helper "$work/a" update v9.9.8 >/dev/null 2>"$work/error"; then
  die "update silently moved to a release without the setup token"
fi
grep -q "predates the setup token" "$work/error" || die "downgrade refusal was not explained"
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.10@$digest" "$work/a/.env" \
  || die "refused downgrade changed the pin"
run_helper "$work/a" update v9.9.8 --allow-unprotected >/dev/null
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.8" "$work/a/.env" \
  || die "explicitly allowed downgrade did not happen"
grep -q "allow-unprotected" "$work/a/ahova-bridge" || die "downgrade replaced the verifying helper"
pass "update refuses releases without the setup token unless allowed"

# 11. update keeps a copy of a locally edited compose.yaml and says so.
printf '# synthetic local edit\n' >> "$work/a/compose.yaml"
output=$(run_helper "$work/a" update v9.9.10)
first_backup=$(ls "$work/a"/compose.yaml.bak-* 2>/dev/null | head -n 1)
[ -n "$first_backup" ] && grep -q "synthetic local edit" "$first_backup" \
  || die "edited compose.yaml was not backed up"
grep -q "synthetic local edit" "$work/a/compose.yaml" && die "compose.yaml was not replaced"
printf '%s' "$output" | grep -q "compose.yaml.bak-" || die "compose.yaml replacement was not announced"
# A later update keeps the earlier backup and adds its own.
printf '# second synthetic edit\n' >> "$work/a/compose.yaml"
run_helper "$work/a" update v9.9.10 >/dev/null
[ "$(ls "$work/a"/compose.yaml.bak-* | wc -l | tr -d ' ')" = "2" ] || die "an earlier compose.yaml backup was overwritten"
grep -q "synthetic local edit" "$first_backup" || die "the first compose.yaml backup changed"
pass "update backs up an edited compose.yaml without overwriting earlier backups"

# 12. A release that cannot be pulled leaves the previous pin, compose file and helper.
make_release v9.9.11 true
printf '# synthetic current helper\n' >> "$work/a/ahova-bridge"
# A subshell keeps the variable from outliving the call, as POSIX sh would otherwise do.
if (export AHOVA_TEST_FAIL_PULL=true; run_helper "$work/a" update v9.9.11) >/dev/null 2>"$work/error"; then
  die "update reported success after a failed pull"
fi
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.10@$digest" "$work/a/.env" \
  || die "failed pull left the new pin"
grep -qx "AHOVA_BRIDGE_VERSION=v9.9.10" "$work/a/.env" || die "failed pull left the new version"
grep -q "synthetic current helper" "$work/a/ahova-bridge" || die "failed pull replaced the helper"
pass "failed pull restores the previous release"

# 13. open hands the token to the browser in a private file, never on a command line.
: > "$work/open.log"; rm -f "$work/open.log.page"
run_helper "$work/a" open
grep -q "TEST-AAAA" "$work/open.log" && die "setup token was passed as a browser argument"
grep -q "setup-token=TEST-AAAA-BBBB-CCCC-DDDD-EEEE" "$work/open.log.page" \
  || die "open did not hand the token to the page"
pass "open keeps the setup token out of the process list"

# 14. Installer failure output, which people send to support, carries no setup token.
if output=$(export AHOVA_TEST_UNHEALTHY=true; run_install "$work/g" v9.9.10 2>&1); then
  die "installer reported success for an unhealthy container"
fi
printf '%s' "$output" | grep -q "did not become healthy" || die "installer failure was not explained"
printf '%s' "$output" | grep -q "TEST-AAAA" && die "installer failure output contains the setup token"
pass "installer failure output has no setup token"

# 15. storage renews the remembered folder identity only when the folder really changes, and
#     says exactly what to do when the container's own user may not write there.
: > "$work/docker.log"
output=$( (export AHOVA_TEST_UNWRITABLE=true; run_helper "$work/a" storage "$work/family's files") )
grep -q "storage-mount-" "$work/docker.log" || die "a new folder kept the old folder's identity"
printf '%s' "$output" | grep -q "sudo chown 10001 \".*/family's files\"" \
  || die "an unwritable folder was not explained"
: > "$work/docker.log"
output=$(run_helper "$work/a" storage "$work/family's files")
grep -q "storage-mount-" "$work/docker.log" && die "choosing the same folder erased its identity"
printf '%s' "$output" | grep -q "chown" && die "a writable folder was reported as a problem"
[ "$(grep -c '^BRIDGE_STORAGE_HOST_PATH=' "$work/a/.env")" = "1" ] || die "storage path was duplicated"
pass "storage renews the folder identity only for a different folder"

# 16. backup writes a private archive as the person who runs it, and leaves nothing on failure.
run_helper "$work/a" backup "$work/backups" >/dev/null
archive=$(ls "$work/backups"/ahova-bridge-state-*.tgz)
tar -tzf "$archive" >/dev/null || die "backup is not a readable archive"
case "$(ls -l "$archive")" in -rw-------*) ;; *) die "backup is readable by others" ;; esac
if (export AHOVA_TEST_FAIL_BACKUP=true; run_helper "$work/a" backup "$work/failed") >/dev/null 2>&1; then
  die "a failed backup was reported as created"
fi
[ -z "$(ls -A "$work/failed")" ] || die "a failed backup left a file behind"
tail -n 1 "$work/docker.log" | grep -q "compose start bridge" || die "Bridge was not started again"
pass "backup is written by the operator and fails cleanly"

printf '%s\n' "Installer checks passed."
