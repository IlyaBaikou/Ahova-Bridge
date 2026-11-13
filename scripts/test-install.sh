#!/usr/bin/env sh
# Exercises scripts/install.sh and `ahova-bridge update` against synthetic local releases with
# stubbed docker. No network, registry, or real container is involved.
set -eu

repository=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
work=$(mktemp -d "${TMPDIR:-/tmp}/ahova-bridge-install-test.XXXXXX")
trap 'rm -rf "$work"' EXIT INT TERM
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
case "$*" in *"exec -T bridge"*) printf 'TEST-AAAA-BBBB-CCCC-DDDD-EEEE\n' ;; esac
exit 0
STUB
cat > "$work/bin/curl" <<STUB
#!/usr/bin/env sh
case "\$*" in *"/health/live"*) exit 0 ;; esac
exec "$real_curl" "\$@"
STUB
chmod +x "$work/bin/docker" "$work/bin/curl"

run_install() {
  PATH="$work/bin:$PATH" AHOVA_TEST_DOCKER_LOG="$work/docker.log" \
    AHOVA_BRIDGE_RELEASE_URL="file://$work/releases" AHOVA_BRIDGE_SKIP_OPEN=true \
    AHOVA_BRIDGE_INSTALL_DIR="$1" AHOVA_BRIDGE_VERSION="$2" AHOVA_BRIDGE_SHA256="${3:-}" \
    sh "$repository/scripts/install.sh"
}

make_release v9.9.9 true
make_release v9.9.8 false
make_release v9.9.7 true
make_release v9.9.10 true

# 1. A verified release installs, pins the release digest, and prints an unlocked setup link.
output=$(run_install "$work/a" v9.9.9)
[ -x "$work/a/ahova-bridge" ] && [ -f "$work/a/compose.yaml" ] || die "files were not installed"
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.9@$digest" "$work/a/.env" \
  || die "image digest was not pinned"
grep -qx "AHOVA_BRIDGE_VERSION=v9.9.9" "$work/a/.env" || die "version was not recorded"
printf '%s' "$output" | grep -q "#setup-token=TEST-AAAA-BBBB-CCCC-DDDD-EEEE" \
  || die "setup link was not printed"
grep -q ":latest" "$work/a/.env" && die ".env follows latest"
pass "verified install pins the release image digest"

# 2. A release published before digests existed pins its own version tag, never latest.
run_install "$work/b" v9.9.8 >/dev/null
grep -qx "AHOVA_BRIDGE_IMAGE=ghcr.io/ilyabaikou/ahova-bridge:9.9.8" "$work/b/.env" \
  || die "legacy release was not pinned to its tag"
pass "legacy release pins its version tag"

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

printf '%s\n' "Installer checks passed."
