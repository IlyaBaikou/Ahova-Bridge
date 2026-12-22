#!/usr/bin/env sh
set -eu

# Installs a published Ahova Bridge release. The operator archive is checked against the
# release's SHA-256 before anything is unpacked, and the container image is pinned to that
# release in .env. Nothing here follows a mutable "latest" image tag.
release_base="${AHOVA_BRIDGE_RELEASE_URL:-https://github.com/IlyaBaikou/Ahova-Bridge/releases/download}"
image_repository="ghcr.io/ilyabaikou/ahova-bridge"
version="${AHOVA_BRIDGE_VERSION:-}"
requested_version="$version"
allow_unprotected="${AHOVA_BRIDGE_ALLOW_UNPROTECTED:-false}"
pinned_sha256="${AHOVA_BRIDGE_SHA256:-}"
install_directory="${AHOVA_BRIDGE_INSTALL_DIR:-${PWD}/ahova-bridge}"
setup_url="http://127.0.0.1:7433"

say() { printf '%s\n' "$*"; }
fail() { printf 'Ahova Bridge: %s\n' "$*" >&2; exit 1; }

# Opens the setup page already unlocked. A URL handed to open/xdg-open stays visible in the
# process list, so the browser is given a private, short-lived local file that carries the
# token to the page instead. Returns 1 when no browser opener is available.
open_setup_page() {
  page_url="$1"; page_token="$2"; page_home="$3"
  if command -v open >/dev/null 2>&1; then opener=open
  elif command -v xdg-open >/dev/null 2>&1; then opener=xdg-open
  else return 1
  fi
  if [ -z "$page_token" ]; then "$opener" "$page_url" >/dev/null 2>&1 || true; return 0; fi
  page_directory=$(mktemp -d "${page_home}/ahova-bridge-open.XXXXXX") || return 1
  (
    umask 077
    printf '%s\n' '<!doctype html><meta charset="utf-8"><meta name="referrer" content="no-referrer">' \
      "<script>location.replace(\"${page_url}/#setup-token=${page_token}\")</script>" \
      > "${page_directory}/open.html"
  )
  "$opener" "${page_directory}/open.html" >/dev/null 2>&1 || true
  ( sleep 20; rm -rf "$page_directory" ) >/dev/null 2>&1 &
  return 0
}

sha256_of() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d ' ' -f 1
  elif command -v shasum >/dev/null 2>&1; then shasum -a 256 "$1" | cut -d ' ' -f 1
  elif command -v openssl >/dev/null 2>&1; then openssl dgst -sha256 -r "$1" | cut -d ' ' -f 1
  else return 1
  fi
}

is_sha256() {
  case "$1" in *[!0-9a-f]*) return 1 ;; esac
  [ "${#1}" -eq 64 ]
}

# Downloads ahova-bridge-<version>.tar.gz, verifies it, and unpacks it into "$2".
fetch_release() {
  release_version="$1"
  release_directory="$2"
  archive="ahova-bridge-${release_version}.tar.gz"
  curl --fail --silent --show-error --location \
    "${release_base}/${release_version}/${archive}" --output "${release_directory}/${archive}" \
    || fail "Could not download ${archive}. Nothing was changed."
  expected="$pinned_sha256"
  if [ -z "$expected" ]; then
    curl --fail --silent --show-error --location \
      "${release_base}/${release_version}/ahova-bridge-${release_version}.sha256" \
      --output "${release_directory}/archive.sha256" \
      || fail "Release ${release_version} has no published checksum. Nothing was changed."
    expected=$(sed -n '1s/^\([0-9A-Fa-f]\{64\}\).*/\1/p' "${release_directory}/archive.sha256")
  fi
  expected=$(printf '%s' "$expected" | tr 'A-F' 'a-f')
  is_sha256 "$expected" || fail "The checksum for ${release_version} is malformed. Nothing was changed."
  actual=$(sha256_of "${release_directory}/${archive}") \
    || fail "sha256sum, shasum, or openssl is required to verify the download."
  [ "$actual" = "$expected" ] \
    || fail "Checksum mismatch for ${archive} (expected ${expected}, got ${actual}). Nothing was changed."
  if tar -tzf "${release_directory}/${archive}" | grep -E '(^/|(^|/)\.\.(/|$))' >/dev/null; then
    fail "${archive} contains an unsafe path. Nothing was changed."
  fi
  tar -xzf "${release_directory}/${archive}" -C "$release_directory"
  [ -f "${release_directory}/ahova-bridge/compose.yaml" ] \
    || fail "${archive} is not an Ahova Bridge operator archive. Nothing was changed."
  say "Verified ${archive} (sha256 ${actual})."
}

# Prefers the immutable digest recorded by the release; older releases pin their version tag.
release_image() {
  release_version="$1"
  recorded=$(sed -n 's/^AHOVA_BRIDGE_IMAGE=//p' "$2/ahova-bridge/release.env" 2>/dev/null | head -n 1)
  if printf '%s' "$recorded" \
    | grep -E "^${image_repository}:[A-Za-z0-9._-]+@sha256:[0-9a-f]{64}\$" >/dev/null; then
    printf '%s' "$recorded"
  else
    printf '%s:%s' "$image_repository" "${release_version#v}"
  fi
}

set_env() {
  env_file="$1"; env_key="$2"; env_value="$3"
  temporary_env=$(mktemp "${env_file}.XXXXXX")
  if [ -f "$env_file" ]; then
    while IFS= read -r line || [ -n "$line" ]; do
      case "$line" in "${env_key}="*) continue ;; esac
      printf '%s\n' "$line" >> "$temporary_env"
    done < "$env_file"
  fi
  printf '%s=%s\n' "$env_key" "$env_value" >> "$temporary_env"
  chmod 600 "$temporary_env"
  mv "$temporary_env" "$env_file"
}

command -v docker >/dev/null 2>&1 || fail "Docker is required. Install Docker Desktop or Docker Engine first."
docker compose version >/dev/null 2>&1 || fail "Docker Compose v2 is required."
command -v curl >/dev/null 2>&1 || fail "curl is required to download the release files."
command -v tar >/dev/null 2>&1 || fail "tar is required to unpack the release files."

if [ -z "$version" ]; then
  say "Finding the latest stable Ahova Bridge release…"
  version=$(curl --fail --silent --show-error --location \
    -H "Accept: application/vnd.github+json" \
    "https://api.github.com/repos/IlyaBaikou/Ahova-Bridge/releases/latest" \
    | sed -n 's/^[[:space:]]*"tag_name":[[:space:]]*"\([^"]*\)".*/\1/p' \
    | head -n 1)
  [ -n "$version" ] || fail "Could not determine the latest stable release. Set AHOVA_BRIDGE_VERSION to a release tag and try again."
fi
printf '%s' "$version" | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$' >/dev/null \
  || fail "\"${version}\" is not a release tag such as v0.2.0."

if [ -d "$install_directory" ] && [ -n "$(find "$install_directory" -mindepth 1 -maxdepth 1 -print -quit 2>/dev/null)" ] \
  && [ ! -f "$install_directory/compose.yaml" ]; then
  fail "${install_directory} is not empty. Choose AHOVA_BRIDGE_INSTALL_DIR or move those files."
fi

download_directory=$(mktemp -d "${TMPDIR:-/tmp}/ahova-bridge-install.XXXXXX")
trap 'rm -rf "$download_directory"' EXIT
trap 'exit 130' INT TERM
say "Downloading Ahova Bridge ${version}…"
fetch_release "$version" "$download_directory"
# release.env first shipped with the release that locks the setup page behind the setup
# token. An older release leaves that page open to every local program, so asking for one
# by tag needs an explicit opt-in, exactly as "ahova-bridge update" does.
if [ ! -f "${download_directory}/ahova-bridge/release.env" ]; then
  if [ -n "$requested_version" ] && [ "$allow_unprotected" != "true" ]; then
    fail "Release ${version} predates the setup token: its setup page is open to any local program. Nothing was changed. To install it anyway, set AHOVA_BRIDGE_ALLOW_UNPROTECTED=true"
  fi
  say "Warning: release ${version} predates the setup token. Its setup page is open to any local program on this computer; update as soon as a newer release is available."
fi
image=$(release_image "$version" "$download_directory")

family_files_created=false
[ -d "$install_directory/family-files" ] || family_files_created=true
mkdir -p "$install_directory/family-files"
say "Installing Ahova Bridge ${version} in ${install_directory}…"
cp "${download_directory}/ahova-bridge/compose.yaml" "${install_directory}/compose.yaml"
cp "${download_directory}/ahova-bridge/.env.example" "${install_directory}/.env.example"
cp "${download_directory}/ahova-bridge/ahova-bridge.sh" "${install_directory}/ahova-bridge"
chmod 700 "${install_directory}/ahova-bridge"

if [ ! -f "$install_directory/.env" ]; then
  cp "$install_directory/.env.example" "$install_directory/.env"
  chmod 600 "$install_directory/.env"
fi
set_env "$install_directory/.env" AHOVA_BRIDGE_VERSION "$version"
set_env "$install_directory/.env" AHOVA_BRIDGE_IMAGE "$image"
say "Pinned container image ${image}"

(
  cd "$install_directory"
  if [ "${AHOVA_BRIDGE_SKIP_PULL:-false}" != "true" ]; then docker compose pull; fi
  # The container runs as its own unprivileged user (uid 10001), which on Linux may not write
  # to a folder that belongs to you. The empty folder created above is handed over; a folder
  # that was already there is never changed.
  if [ "$family_files_created" = "true" ] && [ "$(uname -s)" = "Linux" ]; then
    docker compose run --rm --no-deps -T --user 0 --cap-add CHOWN --entrypoint chown bridge \
      10001 /data/family-files </dev/null >/dev/null 2>&1 \
      || say "Bridge may not be able to write to ${install_directory}/family-files yet. If you use it for family files, run: sudo chown 10001 \"${install_directory}/family-files\""
  fi
  docker compose up -d
)

say "Waiting for the local setup page…"
attempt=0
while [ "$attempt" -lt 30 ]; do
  if curl --fail --silent "${setup_url}/health/live" >/dev/null 2>&1; then
    # The setup page is locked with a token that only this machine can read. It is handed to
    # the browser directly and never printed, so installer output stays safe to share.
    setup_token=$(cd "$install_directory" && docker compose exec -T bridge \
      sh -c 'cat "${Bridge__StateDirectory:-/var/lib/ahova-bridge}/setup-token"' </dev/null 2>/dev/null \
      | tr -d '\r\n' || true)
    case "$setup_token" in *[!A-Za-z0-9-]*) setup_token="" ;; esac
    say "Ahova Bridge is running. Its setup page is ${setup_url}"
    say "Run ${install_directory}/ahova-bridge open to open it unlocked on this computer,"
    say "${install_directory}/ahova-bridge token to print the setup token (keep it private),"
    say "and ${install_directory}/ahova-bridge doctor to check the installation."
    if [ "${AHOVA_BRIDGE_SKIP_OPEN:-false}" != "true" ]; then
      open_setup_page "$setup_url" "$setup_token" "$install_directory" || true
    fi
    exit 0
  fi
  attempt=$((attempt + 1))
  sleep 1
done

(
  cd "$install_directory"
  docker compose ps
  docker compose logs --tail 30 bridge
)
fail "The container started but the local setup page did not become healthy. The status above is safe to share with support."
