#!/usr/bin/env bash
set -Eeuo pipefail
umask 022

readonly APP_NAME="bialalista-api"
readonly APP_USER="bialalista"
readonly APP_GROUP="bialalista"
readonly APP_ROOT="/opt/bialalista"
readonly RELEASES_DIR="${APP_ROOT}/releases"
readonly CURRENT_LINK="${APP_ROOT}/current"
readonly STATE_DIR="/var/lib/bialalista"
readonly TEMP_DIR="${STATE_DIR}/tmp"
readonly CONFIG_DIR="/etc/bialalista"
readonly ENV_FILE="${CONFIG_DIR}/bialalista.env"
readonly SERVICE_FILE="/etc/systemd/system/${APP_NAME}.service"
readonly HEALTH_URL="http://127.0.0.1:8080/healthz"
readonly HEALTH_TIMEOUT_SECONDS=900

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
SOURCE_DIR="$(cd -- "${SCRIPT_DIR}/.." && pwd -P)"
STAGING_DIR=""

usage() {
  cat <<'EOF'
Użycie:
  sudo ./scripts/deploy-linux.sh install
  sudo ./scripts/deploy-linux.sh update

Polecenia budują WhiteListApi.csproj z checkoutu, z którego uruchomiono skrypt.
Przed `update` pobierz żądaną wersję kodu do checkoutu, np. `git pull --ff-only`.
EOF
}

fail() {
  printf 'BŁĄD: %s\n' "$*" >&2
  exit 1
}

cleanup() {
  if [[ -n "${STAGING_DIR}" && -d "${STAGING_DIR}" ]]; then
    rm -rf -- "${STAGING_DIR}"
  fi
}
trap cleanup EXIT

require_root() {
  [[ "$(id -u)" -eq 0 ]] || fail "Uruchom skrypt przez sudo lub jako root."
}

check_source() {
  [[ -f "${SOURCE_DIR}/WhiteListApi.csproj" ]] \
    || fail "Nie znaleziono ${SOURCE_DIR}/WhiteListApi.csproj. Uruchom skrypt z checkoutu repozytorium."
}

install_dotnet_sdk() {
  [[ -f /etc/os-release ]] || fail "Nie można rozpoznać dystrybucji Linux."
  # shellcheck disable=SC1091
  source /etc/os-release

  [[ "${ID:-}" == "debian" ]] || fail "Skrypt obsługuje Debian 12 i 13; wykryto: ${ID:-nieznane}."
  local debian_major="${VERSION_ID%%.*}"
  case "${debian_major}" in
    12|13) ;;
    *) fail "Obsługiwane są Debian 12 i 13; wykryto wersję ${VERSION_ID:-nieznaną}." ;;
  esac

  local architecture
  architecture="$(dpkg --print-architecture)"
  case "${architecture}" in
    amd64|arm64) ;;
    *) fail ".NET 10 z repozytorium Microsoft obsługuje amd64 i arm64; wykryto: ${architecture}." ;;
  esac

  export DEBIAN_FRONTEND=noninteractive
  apt-get update
  apt-get install -y --no-install-recommends ca-certificates curl git tzdata

  if ! command -v dotnet >/dev/null 2>&1 \
      || ! dotnet --list-sdks | grep -qE '^10\.'; then
    local repository_package
    repository_package="$(mktemp --suffix=.deb)"
    curl --fail --silent --show-error --location \
      "https://packages.microsoft.com/config/debian/${debian_major}/packages-microsoft-prod.deb" \
      --output "${repository_package}"
    dpkg -i "${repository_package}"
    rm -f -- "${repository_package}"

    apt-get update
    apt-get install -y --no-install-recommends dotnet-sdk-10.0
  fi

  command -v systemctl >/dev/null 2>&1 || fail "Na tym Debianie nie znaleziono systemd/systemctl."
}

create_service_account_and_directories() {
  if ! getent group "${APP_GROUP}" >/dev/null; then
    groupadd --system "${APP_GROUP}"
  fi

  if ! getent passwd "${APP_USER}" >/dev/null; then
    useradd --system \
      --gid "${APP_GROUP}" \
      --home-dir "${STATE_DIR}" \
      --no-create-home \
      --shell /usr/sbin/nologin \
      "${APP_USER}"
  fi

  [[ "$(id -gn "${APP_USER}")" == "${APP_GROUP}" ]] \
    || fail "Użytkownik ${APP_USER} istnieje, ale nie należy do grupy ${APP_GROUP}."

  install -d -o root -g root -m 0755 "${APP_ROOT}" "${RELEASES_DIR}"
  install -d -o "${APP_USER}" -g "${APP_GROUP}" -m 0750 "${STATE_DIR}" "${TEMP_DIR}"
  install -d -o root -g root -m 0750 "${CONFIG_DIR}"
}

write_default_environment() {
  if [[ ! -e "${ENV_FILE}" ]]; then
    cat >"${ENV_FILE}" <<'EOF'
# Ustawienia aplikacji Biała Lista. Ten plik nie jest nadpisywany przy aktualizacji.
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:8080
TZ=Europe/Warsaw
DOTNET_GCHeapHardLimit=0x20000000
TMPDIR=/var/lib/bialalista/tmp

# Wymagane do dostępu do nowych tras search i WL2 status; ustaw własne klucze:
# CLIENT_QUOTAS=<wygenerowany_losowy_klucz>:5000
# Wymagane w Production: wspólny budżet MF, limity klientów i trwały audyt.
# Ustaw URI usługi Azure Table Storage przed instalacją.
# Poza Azure VM/ACA ustaw poświadczenia Service Principal dla DefaultAzureCredential():
# AZURE_TENANT_ID=
# AZURE_CLIENT_ID=
# AZURE_CLIENT_SECRET=
# Opcjonalnie: trwałe kopie snapshotów w Blob Storage.
# BLOB_STORAGE_URI=
# TABLE_STORAGE_URI=
# AUDIT_TABLE_NAME=whitelistAudit
EOF
  fi

  chown root:root "${ENV_FILE}"
  chmod 0640 "${ENV_FILE}"
}

validate_environment() {
  if ! awk -F= '
    $1 ~ /^[[:space:]]*TABLE_STORAGE_URI[[:space:]]*$/ {
      value = substr($0, index($0, "=") + 1)
      gsub(/^[[:space:]\"]+|[[:space:]\"]+$/, "", value)
      if (length(value) > 0) configured = 1
    }
    END { exit configured ? 0 : 1 }
  ' "${ENV_FILE}"; then
    fail "Ustaw TABLE_STORAGE_URI w ${ENV_FILE}; produkcyjne limity MF i fallback wymagają współdzielonego Azure Table Storage."
  fi

  if ! awk -F= '
    function trim(value) {
      gsub(/^[[:space:]]+|[[:space:]]+$/, "", value)
      return value
    }
    $1 ~ /^[[:space:]]*CLIENT_QUOTAS[[:space:]]*$/ {
      value = substr($0, index($0, "=") + 1)
      value = trim(value)
      if (substr(value, 1, 1) == "\"" && substr(value, length(value), 1) == "\"")
        value = substr(value, 2, length(value) - 2)

      entryCount = split(value, entries, /[,;]/)
      for (i = 1; i <= entryCount; i++) {
        entry = trim(entries[i])
        partCount = split(entry, parts, /[=:]/)
        key = trim(parts[1])
        quota = trim(parts[2])
        if (partCount != 2 || key == "" || quota !~ /^[+]?[0-9]+$/ || quota + 0 <= 0)
          invalid = 1
        else
          configured = 1
      }
    }
    END { exit configured && !invalid ? 0 : 1 }
  ' "${ENV_FILE}"; then
    fail "Ustaw CLIENT_QUOTAS w ${ENV_FILE} z co najmniej jednym kluczem i dodatnim limitem, np. losowy_klucz:5000."
  fi
}

write_systemd_unit() {
  local dotnet_path
  dotnet_path="$(command -v dotnet)"

  cat >"${SERVICE_FILE}" <<EOF
[Unit]
Description=Biała Lista VAT API
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=${APP_USER}
Group=${APP_GROUP}
WorkingDirectory=${CURRENT_LINK}
EnvironmentFile=${ENV_FILE}
ExecStart=${dotnet_path} ${CURRENT_LINK}/WhiteListApi.dll
Restart=on-failure
RestartSec=5
KillSignal=SIGINT
TimeoutStopSec=45
UMask=0027
NoNewPrivileges=true
PrivateDevices=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=${STATE_DIR}

[Install]
WantedBy=multi-user.target
EOF

  chown root:root "${SERVICE_FILE}"
  chmod 0644 "${SERVICE_FILE}"
}

build_release() {
  local revision="source"
  if command -v git >/dev/null 2>&1; then
    revision="$(git -C "${SOURCE_DIR}" rev-parse --short=12 HEAD 2>/dev/null || printf 'source')"
  fi

  local release_id
  release_id="$(date -u +%Y%m%dT%H%M%SZ)-${revision}-$$"
  RELEASE_PATH="${RELEASES_DIR}/${release_id}"
  STAGING_DIR="$(mktemp -d "${RELEASES_DIR}/.build-${release_id}.XXXXXX")"

  printf 'Publikowanie wersji %s...\n' "${release_id}"
  dotnet publish "${SOURCE_DIR}/WhiteListApi.csproj" \
    --configuration Release \
    --framework net10.0 \
    --self-contained false \
    --output "${STAGING_DIR}"

  [[ -f "${STAGING_DIR}/WhiteListApi.dll" ]] \
    || fail "Publikowanie nie utworzyło WhiteListApi.dll."

  mv -- "${STAGING_DIR}" "${RELEASE_PATH}"
  STAGING_DIR=""
  chown -R root:root "${RELEASE_PATH}"
  chmod -R a+rX,go-w "${RELEASE_PATH}"
}

switch_release() {
  local target="$1"
  local next_link="${CURRENT_LINK}.next.$$"
  rm -f -- "${next_link}"
  ln -s -- "${target}" "${next_link}"
  mv -Tf -- "${next_link}" "${CURRENT_LINK}"
}

wait_until_healthy() {
  local timeout_seconds="$1"
  local deadline=$((SECONDS + timeout_seconds))

  while (( SECONDS < deadline )); do
    if curl --fail --silent --show-error --max-time 5 "${HEALTH_URL}" >/dev/null 2>&1; then
      return 0
    fi
    sleep 5
  done
  return 1
}

show_service_logs() {
  journalctl --unit "${APP_NAME}.service" --lines 80 --no-pager >&2 || true
}

rollback_if_possible() {
  local previous_target="$1"

  if [[ -n "${previous_target}" && -d "${previous_target}" ]]; then
    printf 'Przywracam poprzednią wersję: %s\n' "${previous_target}" >&2
    switch_release "${previous_target}"
    systemctl restart "${APP_NAME}.service" || true
    if wait_until_healthy 120; then
      printf 'Poprzednia wersja ponownie odpowiada poprawnie.\n' >&2
    else
      printf 'Poprzednia wersja również nie osiągnęła Healthy.\n' >&2
    fi
  else
    printf 'Brak poprzedniej wersji do przywrócenia. Bieżące logi usługi: \n' >&2
  fi

  show_service_logs
}

prune_old_releases() {
  local current_target previous_target
  current_target="$(readlink -f "${CURRENT_LINK}")"
  previous_target="${1:-}"

  local index=0
  local release_name release_path
  while IFS= read -r release_name; do
    [[ -n "${release_name}" ]] || continue
    release_path="${RELEASES_DIR}/${release_name}"
    if (( index >= 5 )) \
        && [[ "${release_path}" != "${current_target}" ]] \
        && [[ "${release_path}" != "${previous_target}" ]]; then
      rm -rf -- "${release_path}"
    fi
    index=$((index + 1))
  done < <(find "${RELEASES_DIR}" -mindepth 1 -maxdepth 1 -type d -printf '%f\n' | sort -r)
}

deploy() {
  local action="$1"

  if [[ "${action}" == "update" ]]; then
    [[ -f "${SERVICE_FILE}" && -L "${CURRENT_LINK}" ]] \
      || fail "Aplikacja nie jest jeszcze zainstalowana; użyj polecenia install."
  fi

  install_dotnet_sdk
  create_service_account_and_directories
  write_default_environment
  validate_environment

  local previous_target=""
  if [[ -L "${CURRENT_LINK}" ]]; then
    previous_target="$(readlink -f "${CURRENT_LINK}" || true)"
  elif [[ -e "${CURRENT_LINK}" ]]; then
    fail "${CURRENT_LINK} istnieje i nie jest dowiązaniem utworzonym przez ten skrypt."
  fi

  build_release
  write_systemd_unit
  systemctl daemon-reload
  switch_release "${RELEASE_PATH}"
  systemctl enable "${APP_NAME}.service"

  printf 'Uruchamiam usługę i czekam na %s (do %s s)...\n' \
    "${HEALTH_URL}" "${HEALTH_TIMEOUT_SECONDS}"
  if ! systemctl restart "${APP_NAME}.service"; then
    printf 'Nie udało się uruchomić usługi.\n' >&2
    rollback_if_possible "${previous_target}"
    exit 1
  fi

  if ! wait_until_healthy "${HEALTH_TIMEOUT_SECONDS}"; then
    printf 'Nowa wersja nie osiągnęła stanu Healthy w wyznaczonym czasie.\n' >&2
    rollback_if_possible "${previous_target}"
    exit 1
  fi

  prune_old_releases "${previous_target}"
  printf '\nGotowe. Usługa: %s.service\n' "${APP_NAME}"
  printf 'Adres lokalny: http://127.0.0.1:8080\n'
  printf 'Konfiguracja: %s\n' "${ENV_FILE}"
  printf 'Logi: journalctl -u %s.service -f\n' "${APP_NAME}"
}

main() {
  [[ "$#" -eq 1 ]] || { usage >&2; exit 2; }
  case "$1" in
    install|update) ;;
    -h|--help|help) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
  esac

  require_root
  check_source
  deploy "$1"
}

main "$@"
