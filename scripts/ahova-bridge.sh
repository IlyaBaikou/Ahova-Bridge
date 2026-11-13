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

command_name="${1:-}"
case "$command_name" in
  open)
    setup_url="http://127.0.0.1:7433"
    token=$(setup_token)
    if [ -n "$token" ]; then setup_url="${setup_url}/#setup-token=${token}"; fi
    if command -v open >/dev/null 2>&1; then open "$setup_url"
    elif command -v xdg-open >/dev/null 2>&1; then xdg-open "$setup_url"
    else printf '%s\n' "Open ${setup_url}"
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
    [ -n "$token" ] || fail "No setup token yet. Start Bridge with ./ahova-bridge start, or read it from ./ahova-bridge logs."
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
    temporary_env=$(mktemp "${script_directory}/.env.XXXXXX")
    trap 'rm -f "$temporary_env"' EXIT INT TERM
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
    docker compose up -d --force-recreate bridge
    printf '%s\n' "Family storage folder: ${storage_path}"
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
    version="${2:-${AHOVA_BRIDGE_VERSION:-}}"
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
    trap 'rm -rf "$download_directory"' EXIT INT TERM
    fetch_release "$version" "$download_directory"
    image=$(release_image "$version" "$download_directory")
    cp "${download_directory}/ahova-bridge/compose.yaml" compose.yaml
    cp "${download_directory}/ahova-bridge/.env.example" .env.example
    set_env AHOVA_BRIDGE_VERSION "$version"
    set_env AHOVA_BRIDGE_IMAGE "$image"
    printf '%s\n' "Pinned container image ${image}"
    docker compose pull
    docker compose up -d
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
    trap 'docker compose start bridge >/dev/null 2>&1 || true' EXIT INT TERM
    docker compose run --rm --no-deps -v "${backup_directory}:/backup" \
      --entrypoint sh bridge -c "tar -czf /backup/${backup_name} -C /var/lib/ahova-bridge ."
    docker compose start bridge
    trap - EXIT INT TERM
    chmod 600 "${backup_directory}/${backup_name}" 2>/dev/null || true
    printf '%s\n' "Created ${backup_directory}/${backup_name}"
    printf '%s\n' "This encrypted-by-you archive contains the installation credential. Store it privately."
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
