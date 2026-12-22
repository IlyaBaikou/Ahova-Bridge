#!/usr/bin/env sh
set -eu

script_directory=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
cd "$script_directory"

usage() {
  printf '%s\n' \
    "Usage: ./ahova-bridge <open|token|doctor|storage|status|logs|start|stop|restart|update|backup|uninstall>" \
    "" \
    "  open       Open the local setup and status page, already unlocked" \
    "  token      Print the setup token; add --rotate to replace it" \
    "  update     Move to the latest verified release, or to the release tag you name" \
    "             A release from before the setup token needs --allow-unprotected" \
    "  doctor     Check Docker, configuration, process health, and readiness" \
    "  storage    Choose the family folder without editing .env" \
    "  backup     Create a protected Bridge credential/state backup" \
    "  uninstall  Remove the container but keep state and family files" \
    "             Add --purge-local-state to also remove the credential volume"
}

release_base="${AHOVA_BRIDGE_RELEASE_URL:-https://github.com/IlyaBaikou/Ahova-Bridge/releases/download}"
image_repository="ghcr.io/ilyabaikou/ahova-bridge"
pinned_sha256="${AHOVA_BRIDGE_SHA256:-}"

fail() { printf 'Ahova Bridge: %s\n' "$*" >&2; exit 1; }

# The setup page only unlocks with a token stored in Bridge's owner-only state volume.
setup_token() {
  token=$(docker compose exec -T bridge \
    sh -c 'cat "${Bridge__StateDirectory:-/var/lib/ahova-bridge}/setup-token"' </dev/null 2>/dev/null \
    | tr -d '\r\n' || true)
  case "$token" in *[!A-Za-z0-9-]*) token="" ;; esac
  printf '%s' "$token"
}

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
  printf '%s\n' "Verified ${archive} (sha256 ${actual})."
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
  env_key="$1"; env_value="$2"
  temporary_env=$(mktemp "${script_directory}/.env.XXXXXX")
  if [ -f .env ]; then
    while IFS= read -r line || [ -n "$line" ]; do
      case "$line" in "${env_key}="*) continue ;; esac
      printf '%s\n' "$line" >> "$temporary_env"
    done < .env
  fi
  printf '%s=%s\n' "$env_key" "$env_value" >> "$temporary_env"
  chmod 600 "$temporary_env"
  mv "$temporary_env" .env
}

# Prints the folder that .env currently mounts, as an absolute path when it exists.
current_storage_path() {
  recorded_path=$(sed -n 's/^BRIDGE_STORAGE_HOST_PATH=//p' .env 2>/dev/null | tail -n 1)
  case "$recorded_path" in
    \'*\') recorded_path=$(printf '%s' "$recorded_path" | sed "s/^'//; s/'\$//; s/\\\\'/'/g") ;;
    \"*\") recorded_path=$(printf '%s' "$recorded_path" | sed 's/^"//; s/"$//') ;;
  esac
  recorded_path="${recorded_path:-./family-files}"
  (CDPATH= cd -- "$recorded_path" 2>/dev/null && pwd -P) || printf '%s' "$recorded_path"
}

# The container runs as its own unprivileged user (uid 10001). On Linux a folder that belongs
# to you is not writable for it, and Bridge would only report "storage needs attention".
report_storage_access() {
  if docker compose run --rm --no-deps -T --entrypoint sh bridge \
    -c 'test -r /data/family-files && test -w /data/family-files' </dev/null >/dev/null 2>&1; then
    return 0
  fi
  printf '%s\n' "! Bridge cannot write to $1" \
    "  The container uses its own user with id 10001. Give it this folder with:" \
    "    sudo chown 10001 \"$1\"" \
    "  For a network share, allow that user id to write in the share or mount settings." \
    "  A folder that must stay read-only needs Read only in the setup page."
}

command_name="${1:-}"
case "$command_name" in
  open)
    setup_url="http://127.0.0.1:7433"
    if ! open_setup_page "$setup_url" "$(setup_token)" "$script_directory"; then
      printf '%s\n' "Open ${setup_url} on this computer and paste the token from ./ahova-bridge token"
    fi
    ;;
  token)
    if [ "${2:-}" = "--rotate" ]; then
      docker compose exec -T bridge \
        sh -c 'rm -f "${Bridge__StateDirectory:-/var/lib/ahova-bridge}/setup-token"' </dev/null
      docker compose restart bridge
      attempt=0
      while [ "$attempt" -lt 30 ] && [ -z "$(setup_token)" ]; do
        attempt=$((attempt + 1))
        sleep 1
      done
    fi
    token=$(setup_token)
    [ -n "$token" ] || fail "No setup token yet. Start Bridge with ./ahova-bridge start and try again."
    printf '%s\n' "$token"
    ;;
  doctor)
    command -v docker >/dev/null 2>&1 || { printf '%s\n' "✗ Docker is not installed"; exit 1; }
    docker compose version >/dev/null 2>&1 || { printf '%s\n' "✗ Docker Compose v2 is unavailable"; exit 1; }
    docker compose config --quiet
    printf '%s\n' "✓ Docker and configuration"
    docker compose ps bridge
    if command -v curl >/dev/null 2>&1 && curl --fail --silent http://127.0.0.1:7433/health/live >/dev/null; then
      printf '%s\n' "✓ Bridge process is healthy"
    else
      printf '%s\n' "✗ Bridge process is not answering on localhost:7433"
      exit 1
    fi
    if curl --fail --silent http://127.0.0.1:7433/health/ready >/dev/null; then
      printf '%s\n' "✓ Pairing, Ahova contact, and enabled capabilities are ready"
    else
      printf '%s\n' "! Setup is incomplete or an enabled capability needs attention"
      printf '%s\n' "  Run ./ahova-bridge open for an actionable check"
    fi
    ;;
  storage)
    storage_path="${2:-}"
    [ -n "$storage_path" ] || {
      printf '%s\n' "Usage: ./ahova-bridge storage /path/to/family-folder"
      exit 1
    }
    mkdir -p "$storage_path"
    storage_path=$(CDPATH= cd -- "$storage_path" && pwd -P)
    previous_path=$(current_storage_path)
    temporary_env=$(mktemp "${script_directory}/.env.XXXXXX")
    trap 'rm -f "$temporary_env"' EXIT
    trap 'exit 130' INT TERM
    if [ -f .env ]; then
      while IFS= read -r line || [ -n "$line" ]; do
        case "$line" in BRIDGE_STORAGE_HOST_PATH=*) continue ;; esac
        printf '%s\n' "$line" >> "$temporary_env"
      done < .env
    fi
    escaped_path=$(printf '%s' "$storage_path" | sed "s/'/\\\\'/g")
    printf "BRIDGE_STORAGE_HOST_PATH='%s'\n" "$escaped_path" >> "$temporary_env"
    chmod 600 "$temporary_env"
    mv "$temporary_env" .env
    trap - EXIT INT TERM
    # Bridge remembers the identity of the folder it was given and refuses a different one,
    # so a missing disk is never mistaken for an empty archive. Choosing another folder here
    # is the one case where that memory must be renewed.
    if [ "$previous_path" != "$storage_path" ]; then
      docker compose stop bridge
      docker compose run --rm --no-deps -T --entrypoint sh bridge \
        -c 'rm -f "${Bridge__StateDirectory:-/var/lib/ahova-bridge}"/storage-mount-*.id' </dev/null
    fi
    docker compose up -d --force-recreate bridge
    printf '%s\n' "Family storage folder: ${storage_path}"
    report_storage_access "$storage_path"
    printf '%s\n' "Bridge restarted. Open the setup page and select Save and test."
    ;;
  status) docker compose ps bridge ;;
  logs) docker compose logs --tail "${2:-100}" bridge ;;
  start) docker compose up -d ;;
  stop) docker compose stop bridge ;;
  restart) docker compose restart bridge ;;
  update)
    # Moves to a published release whose operator archive matches its SHA-256, then pins the
    # container image of that release. It never follows a mutable "latest" image tag.
    command -v curl >/dev/null 2>&1 || fail "curl is required to download the release files."
    command -v tar >/dev/null 2>&1 || fail "tar is required to unpack the release files."
    version=""
    allow_unprotected=false
    shift
    for argument in "$@"; do
      case "$argument" in
        --allow-unprotected) allow_unprotected=true ;;
        -*) fail "Unknown update option ${argument}." ;;
        *) version="$argument" ;;
      esac
    done
    version="${version:-${AHOVA_BRIDGE_VERSION:-}}"
    if [ -z "$version" ]; then
      version=$(curl --fail --silent --show-error --location \
        -H "Accept: application/vnd.github+json" \
        "https://api.github.com/repos/IlyaBaikou/Ahova-Bridge/releases/latest" \
        | sed -n 's/^[[:space:]]*"tag_name":[[:space:]]*"\([^"]*\)".*/\1/p' \
        | head -n 1)
      [ -n "$version" ] || fail "Could not determine the latest stable release. Run ./ahova-bridge update v0.2.0 with the tag you want."
    fi
    printf '%s' "$version" | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$' >/dev/null \
      || fail "\"${version}\" is not a release tag such as v0.2.0."
    download_directory=$(mktemp -d "${TMPDIR:-/tmp}/ahova-bridge-update.XXXXXX")
    trap 'rm -rf "$download_directory"' EXIT
    trap 'exit 130' INT TERM
    fetch_release "$version" "$download_directory"
    # release.env first shipped with the release that locks the setup page behind the setup
    # token. Anything older serves that page to every local process without it.
    if [ ! -f "${download_directory}/ahova-bridge/release.env" ] && [ "$allow_unprotected" != "true" ]; then
      fail "Release ${version} predates the setup token: its setup page is open to any local program. Nothing was changed. To install it anyway, run ./ahova-bridge update ${version} --allow-unprotected"
    fi
    image=$(release_image "$version" "$download_directory")
    # Keep what is about to be replaced, so a failed start can be undone and local edits to
    # compose.yaml are not lost.
    [ ! -f .env ] || cp -p .env "${download_directory}/previous.env"
    [ ! -f compose.yaml ] || cp -p compose.yaml "${download_directory}/previous.compose.yaml"
    if [ -f compose.yaml ] \
      && ! cmp -s compose.yaml "${download_directory}/ahova-bridge/compose.yaml"; then
      # Each replaced copy gets its own name, so an earlier backup is never overwritten;
      # the five newest are kept.
      backup="compose.yaml.bak-$(date -u +%Y%m%d%H%M%S)"
      while [ -e "$backup" ]; do backup="${backup}x"; done
      cp -p compose.yaml "$backup"
      ls -1t compose.yaml.bak-* 2>/dev/null | sed -n '6,$p' | while IFS= read -r stale; do
        rm -f -- "$stale"
      done
      printf '%s\n' "compose.yaml differs from release ${version} and will be replaced. Your copy was saved as ${backup}; re-apply any local changes from it."
    fi
    cp "${download_directory}/ahova-bridge/compose.yaml" compose.yaml
    cp "${download_directory}/ahova-bridge/.env.example" .env.example
    set_env AHOVA_BRIDGE_VERSION "$version"
    set_env AHOVA_BRIDGE_IMAGE "$image"
    printf '%s\n' "Pinned container image ${image}"
    if ! docker compose pull || ! docker compose up -d --wait --wait-timeout 120; then
      [ ! -f "${download_directory}/previous.env" ] || cp -p "${download_directory}/previous.env" .env
      [ ! -f "${download_directory}/previous.compose.yaml" ] \
        || cp -p "${download_directory}/previous.compose.yaml" compose.yaml
      fail "Release ${version} could not be pulled or started. The previous pin, compose.yaml and helper were restored; run ./ahova-bridge start to return to the previous release."
    fi
    printf '%s\n' "Updated to ${version}. Run ./ahova-bridge doctor after the first heartbeat."
    # Replace this helper last and atomically; releases older than the verified updater keep
    # the current helper so a rollback cannot remove verification.
    if [ -f "${download_directory}/ahova-bridge/release.env" ]; then
      cp "${download_directory}/ahova-bridge/ahova-bridge.sh" "${script_directory}/.ahova-bridge.new"
      chmod 700 "${script_directory}/.ahova-bridge.new"
      mv -f "${script_directory}/.ahova-bridge.new" "${script_directory}/$(basename -- "$0")"
    fi
    rm -rf "$download_directory"
    trap - EXIT INT TERM
    exit 0
    ;;
  backup)
    backup_directory="${2:-${script_directory}/backups}"
    mkdir -p "$backup_directory"
    chmod 700 "$backup_directory"
    backup_name="ahova-bridge-state-$(date -u +%Y%m%dT%H%M%SZ).tgz"
    docker compose stop bridge
    trap 'docker compose start bridge >/dev/null 2>&1 || true' EXIT
    trap 'exit 130' INT TERM
    # The archive is streamed out and written by you: the container's own user may not write
    # into this folder.
    backup_partial="${backup_directory}/.${backup_name}.partial"
    if ! (umask 077; docker compose run --rm --no-deps -T --entrypoint tar bridge \
      -czf - -C /var/lib/ahova-bridge . </dev/null > "$backup_partial") \
      || ! tar -tzf "$backup_partial" >/dev/null 2>&1; then
      rm -f "$backup_partial"
      fail "The backup could not be created. Bridge keeps running and nothing was changed."
    fi
    mv "$backup_partial" "${backup_directory}/${backup_name}"
    docker compose start bridge
    trap - EXIT INT TERM
    printf '%s\n' "Created ${backup_directory}/${backup_name}"
    printf '%s\n' "This archive is not encrypted and contains the installation credential. Store it privately."
    ;;
  uninstall)
    if [ "${2:-}" = "--purge-local-state" ]; then
      printf '%s' "Type PURGE to remove the local pairing credential and receipts: "
      read -r confirmation
      [ "$confirmation" = "PURGE" ] || { printf '%s\n' "Cancelled."; exit 1; }
      docker compose down --volumes
      printf '%s\n' "Container and Bridge state removed. Files in family-files were kept."
    else
      docker compose down
      printf '%s\n' "Container removed. Bridge state and family files were kept."
    fi
    ;;
  *) usage; [ -n "$command_name" ] && exit 1 ;;
esac
