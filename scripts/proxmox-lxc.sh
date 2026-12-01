#!/usr/bin/env bash
set -Eeuo pipefail

# Samodzielny skrypt tworzący kontener LXC (Debian 12/13) na hoście Proxmox VE
# i instalujący Biała Lista VAT API przy użyciu scripts/deploy-linux.sh.
#
# Uruchomienie na hoście Proxmox VE (jako root):
#   bash -c "$(curl -fsSL https://raw.githubusercontent.com/tpython/BialaLista/main/scripts/proxmox-lxc.sh)"
#
# Tryb nieinteraktywny (wszystkie zmienne opcjonalne):
#   NONINTERACTIVE=1 CTID=120 HOSTNAME=bialalista-api RAM=2048 DISK_GB=10 ./scripts/proxmox-lxc.sh

readonly APP_NAME="bialalista-api"
readonly DEFAULT_REPO_URL="https://github.com/tpython/BialaLista.git"
readonly DEFAULT_REPO_REF="main"
readonly SRC_DIR_IN_CT="/opt/bialalista-src"

# Kolory i komunikaty
if [[ -t 1 ]]; then
  RD=$'\033[01;31m'
  YW=$'\033[33m'
  GN=$'\033[1;92m'
  BL=$'\033[36m'
  CL=$'\033[m'
else
  RD="" YW="" GN="" BL="" CL=""
fi

info()  { printf '%s[INFO]%s %s\n' "${BL}" "${CL}" "$*"; }
ok()    { printf '%s[OK]%s %s\n' "${GN}" "${CL}" "$*"; }
warn()  { printf '%s[UWAGA]%s %s\n' "${YW}" "${CL}" "$*"; }
fail()  { printf '%s[BŁĄD]%s %s\n' "${RD}" "${CL}" "$*" >&2; exit 1; }

CREATED_CTID=""
cleanup_on_error() {
  local exit_code=$?
  if (( exit_code != 0 )) && [[ -n "${CREATED_CTID}" ]]; then
    warn "Instalacja nie powiodła się dla kontenera CT ${CREATED_CTID}."
    warn "Aby usunąć niedokończony kontener: pct stop ${CREATED_CTID} 2>/dev/null || true; pct destroy ${CREATED_CTID}"
  fi
}
trap cleanup_on_error EXIT

require_proxmox_host() {
  [[ "$(id -u)" -eq 0 ]] || fail "Uruchom skrypt jako root na hoście Proxmox VE."
  for cmd in pct pvesm pveam pvesh openssl awk; do
    command -v "${cmd}" >/dev/null 2>&1 || fail "Brak polecenia '${cmd}'. Ten skrypt musi być uruchomiony na hoście Proxmox VE."
  done
}

prompt_with_default() {
  local prompt_text="$1"
  local default_value="$2"
  local var_name="$3"

  if [[ "${NONINTERACTIVE:-0}" == "1" ]] || [[ ! -t 0 ]]; then
    printf -v "${var_name}" '%s' "${default_value}"
    return 0
  fi

  local answer=""
  read -r -p "${prompt_text} [${default_value}]: " answer
  if [[ -z "${answer}" ]]; then
    answer="${default_value}"
  fi
  printf -v "${var_name}" '%s' "${answer}"
}

detect_next_ctid() {
  local next_id
  next_id="$(pvesh get /cluster/nextid 2>/dev/null || true)"
  if [[ "${next_id}" =~ ^[0-9]+$ ]]; then
    printf '%s\n' "${next_id}"
    return 0
  fi

  local candidate=100
  while pct status "${candidate}" >/dev/null 2>&1 || qm status "${candidate}" >/dev/null 2>&1; do
    candidate=$((candidate + 1))
  done
  printf '%s\n' "${candidate}"
}

list_storages_for_content() {
  local content_type="$1"
  pvesm status -content "${content_type}" 2>/dev/null | awk 'NR>1 && $2 == "active" {print $1}'
}

detect_default_storage() {
  local content_type="$1"
  local storages
  storages="$(list_storages_for_content "${content_type}")"
  [[ -n "${storages}" ]] || fail "Nie znaleziono aktywnego magazynu Proxmox obsługującego '${content_type}'."

  if printf '%s\n' "${storages}" | grep -qx 'local-lvm'; then
    printf 'local-lvm\n'
  elif printf '%s\n' "${storages}" | grep -qx 'local-zfs'; then
    printf 'local-zfs\n'
  elif printf '%s\n' "${storages}" | grep -qx 'local'; then
    printf 'local\n'
  else
    printf '%s\n' "${storages}" | head -n1
  fi
}

detect_default_bridge() {
  if ip link show vmbr0 >/dev/null 2>&1; then
    printf 'vmbr0\n'
    return 0
  fi
  local first_bridge
  first_bridge="$(ip -o link show type bridge 2>/dev/null | awk -F': ' 'NR==1 {print $2}')"
  printf '%s\n' "${first_bridge:-vmbr0}"
}

resolve_debian_template() {
  local debian_major="$1"
  local template_storage="$2"
  local arch="$3"

  info "Aktualizuję listę szablonów LXC (pveam update)..."
  pveam update >/dev/null

  local template_name
  template_name="$(pveam available --section system \
    | awk -v ver="${debian_major}" -v arch="${arch}" '$2 ~ "^debian-" ver "-standard_.*_" arch "\\.tar\\." {print $2}' \
    | sort -V | tail -n1)"

  if [[ -z "${template_name}" && "${debian_major}" == "13" ]]; then
    warn "Szablon Debian 13 (${arch}) nie jest dostępny w pveam; wybieram Debian 12."
    template_name="$(pveam available --section system \
      | awk -v arch="${arch}" '$2 ~ "^debian-12-standard_.*_" arch "\\.tar\\." {print $2}' \
      | sort -V | tail -n1)"
  fi

  [[ -n "${template_name}" ]] || fail "Nie znaleziono szablonu Debiana (${debian_major}, ${arch}) w pveam."

  local expected_volid="${template_storage}:vztmpl/${template_name}"
  if ! pveam list "${template_storage}" | awk '{print $1}' | grep -qFx "${expected_volid}"; then
    info "Pobieram szablon ${template_name} do ${template_storage}..."
    pveam download "${template_storage}" "${template_name}"
  else
    ok "Szablon ${template_name} jest już pobrany w ${template_storage}."
  fi

  TEMPLATE_VOLID="${expected_volid}"
}

validate_client_quotas() {
  local quotas="$1"
  awk -v value="${quotas}" '
    function trim(s) { gsub(/^[[:space:]]+|[[:space:]]+$/, "", s); return s }
    BEGIN {
      n = split(value, entries, /[,;]/)
      for (i = 1; i <= n; i++) {
        entry = trim(entries[i])
        if (entry == "") { invalid = 1; continue }
        m = split(entry, parts, /[=:]/)
        key = trim(parts[1])
        limit = trim(parts[2])
        if (m != 2 || key == "" || limit !~ /^[+]?[0-9]+$/ || limit + 0 <= 0)
          invalid = 1
        else
          valid_count++
      }
      exit (valid_count > 0 && !invalid) ? 0 : 1
    }
  '
}

wait_for_ct_network() {
  local ctid="$1"
  local attempts=0
  info "Oczekiwanie na uruchomienie systemd i sieci w CT ${ctid}..."
  while (( attempts < 30 )); do
    if pct exec "${ctid}" -- bash -c 'getent hosts deb.debian.org >/dev/null 2>&1' 2>/dev/null; then
      return 0
    fi
    attempts=$((attempts + 1))
    sleep 2
  done
  fail "Kontener CT ${ctid} nie uzyskał dostępu do sieci/DNS w oczekiwanym czasie."
}

print_banner() {
  cat <<EOF
${GN}============================================================${CL}
${GN}  Biała Lista VAT API — Instalator LXC dla Proxmox VE${CL}
${GN}============================================================${CL}
EOF
}

main() {
  require_proxmox_host
  print_banner

  local default_ctid default_rootfs_storage default_tmpl_storage default_bridge
  default_ctid="$(detect_next_ctid)"
  default_rootfs_storage="$(detect_default_storage rootdir)"
  default_tmpl_storage="$(detect_default_storage vztmpl)"
  default_bridge="$(detect_default_bridge)"

  local ctid="${CTID:-}"
  local hostname="${HOSTNAME_CT:-}"
  local cores="${CORES:-}"
  local ram="${RAM:-}"
  local disk_gb="${DISK_GB:-}"
  local debian_ver="${DEBIAN_VERSION:-}"
  local rootfs_storage="${ROOTFS_STORAGE:-}"
  local tmpl_storage="${TEMPLATE_STORAGE:-}"
  local bridge="${BRIDGE:-}"
  local net_ip="${NET_IP:-}"
  local gateway="${GATEWAY:-}"
  local nameserver="${NAMESERVER:-}"
  local repo_url="${REPO_URL:-${DEFAULT_REPO_URL}}"
  local repo_ref="${REPO_REF:-${DEFAULT_REPO_REF}}"
  local client_quotas="${CLIENT_QUOTAS:-}"
  local trusted_proxy_ips="${TRUSTED_PROXY_IPS:-}"
  local trusted_proxy_networks="${TRUSTED_PROXY_NETWORKS:-}"

  [[ -n "${ctid}" ]]           || prompt_with_default "ID kontenera (CTID)" "${default_ctid}" ctid
  [[ "${ctid}" =~ ^[0-9]+$ ]]  || fail "Niepoprawne CTID: ${ctid}"
  if pct status "${ctid}" >/dev/null 2>&1 || qm status "${ctid}" >/dev/null 2>&1; then
    fail "CTID/VMID ${ctid} już istnieje."
  fi

  [[ -n "${hostname}" ]]       || prompt_with_default "Hostname kontenera" "${APP_NAME}" hostname
  [[ -n "${debian_ver}" ]]     || prompt_with_default "Wersja Debiana (12 lub 13)" "12" debian_ver
  case "${debian_ver}" in
    12|13) ;;
    *) fail "Obsługiwane wersje Debiana to 12 lub 13 (podano: ${debian_ver})." ;;
  esac

  [[ -n "${cores}" ]]          || prompt_with_default "Liczba vCPU (cores)" "2" cores
  [[ -n "${ram}" ]]            || prompt_with_default "RAM w MiB (min. 1536 do kompilacji .NET 10)" "2048" ram
  [[ -n "${disk_gb}" ]]        || prompt_with_default "Rozmiar dysku w GB" "10" disk_gb

  if [[ -z "${rootfs_storage}" ]]; then
    info "Dostępne magazyny rootfs: $(list_storages_for_content rootdir | paste -sd ', ' -)"
    prompt_with_default "Magazyn na dysk kontenera (rootfs)" "${default_rootfs_storage}" rootfs_storage
  fi
  if [[ -z "${tmpl_storage}" ]]; then
    info "Dostępne magazyny szablonów: $(list_storages_for_content vztmpl | paste -sd ', ' -)"
    prompt_with_default "Magazyn na szablony LXC" "${default_tmpl_storage}" tmpl_storage
  fi

  [[ -n "${bridge}" ]]         || prompt_with_default "Mostek sieciowy (bridge)" "${default_bridge}" bridge
  [[ -n "${net_ip}" ]]         || prompt_with_default "Adres IPv4 (dhcp lub CIDR np. 192.168.1.50/24)" "dhcp" net_ip
  if [[ "${net_ip,,}" == "dhcp" ]]; then
    net_ip="dhcp"
  fi

  local net0_spec="name=eth0,bridge=${bridge},ip=${net_ip}"
  local dns_args=()
  if [[ "${net_ip}" != "dhcp" ]]; then
    [[ "${net_ip}" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+/[0-9]+$ ]] \
      || fail "Statyczny adres IP musi mieć maskę CIDR, np. 192.168.1.50/24 (podano: ${net_ip})."
    [[ -n "${gateway}" ]]    || prompt_with_default "Brama domyślna IPv4 (gateway)" "" gateway
    [[ -n "${gateway}" ]]    || fail "Dla statycznego IP wymagane jest podanie bramy (GATEWAY)."
    net0_spec="${net0_spec},gw=${gateway}"

    [[ -n "${nameserver}" ]] || prompt_with_default "Serwer DNS (opcjonalny)" "1.1.1.1" nameserver
    if [[ -n "${nameserver}" ]]; then
      dns_args=(--nameserver "${nameserver}")
    fi
  fi

  local generated_key=""
  if [[ -z "${client_quotas}" ]]; then
    generated_key="$(openssl rand -hex 32)"
    client_quotas="${generated_key}:5000"
  else
    validate_client_quotas "${client_quotas}" \
      || fail "Niepoprawny format CLIENT_QUOTAS='${client_quotas}'. Oczekiwany format: klucz:dodatni_limit (np. mojklucz:5000)."
  fi

  local arch
  case "$(uname -m)" in
    x86_64) arch="amd64" ;;
    aarch64|arm64) arch="arm64" ;;
    *) fail "Nieobsługiwana architektura hosta: $(uname -m)" ;;
  esac

  resolve_debian_template "${debian_ver}" "${tmpl_storage}" "${arch}"

  info "Tworzę kontener LXC CT ${ctid} (${hostname}, ${cores} vCPU, ${ram} MiB RAM, ${disk_gb} GB)..."
  pct create "${ctid}" "${TEMPLATE_VOLID}" \
    --hostname "${hostname}" \
    --arch "${arch}" \
    --cores "${cores}" \
    --memory "${ram}" \
    --swap 512 \
    --rootfs "${rootfs_storage}:${disk_gb}" \
    --net0 "${net0_spec}" \
    "${dns_args[@]}" \
    --ostype debian \
    --unprivileged 1 \
    --features nesting=1 \
    --onboot 1 \
    --start 0

  CREATED_CTID="${ctid}"

  info "Uruchamiam kontener CT ${ctid}..."
  pct start "${ctid}"
  wait_for_ct_network "${ctid}"

  info "Instaluję zależności bazowe i pobieram kod z ${repo_url} (${repo_ref})..."
  pct exec "${ctid}" -- env \
    DEBIAN_FRONTEND=noninteractive \
    REPO_URL="${repo_url}" \
    REPO_REF="${repo_ref}" \
    SRC_DIR="${SRC_DIR_IN_CT}" \
    CLIENT_QUOTAS="${client_quotas}" \
    TRUSTED_PROXY_IPS="${trusted_proxy_ips}" \
    TRUSTED_PROXY_NETWORKS="${trusted_proxy_networks}" \
    bash -s <<'CT_EOF'
set -Eeuo pipefail

apt-get update
apt-get install -y --no-install-recommends ca-certificates curl git tzdata

rm -rf -- "${SRC_DIR}"
git clone --branch "${REPO_REF}" "${REPO_URL}" "${SRC_DIR}"

install -d -o root -g root -m 0750 /etc/bialalista
cat >/etc/bialalista/bialalista.env <<EOF
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://0.0.0.0:8080
TZ=Europe/Warsaw
DOTNET_GCHeapHardLimit=0x20000000
TMPDIR=/var/lib/bialalista/tmp
CLIENT_QUOTAS=${CLIENT_QUOTAS}
EOF

if [[ -n "${TRUSTED_PROXY_IPS:-}" ]]; then
  printf 'TRUSTED_PROXY_IPS=%s\n' "${TRUSTED_PROXY_IPS}" >>/etc/bialalista/bialalista.env
fi
if [[ -n "${TRUSTED_PROXY_NETWORKS:-}" ]]; then
  printf 'TRUSTED_PROXY_NETWORKS=%s\n' "${TRUSTED_PROXY_NETWORKS}" >>/etc/bialalista/bialalista.env
fi

chown root:root /etc/bialalista/bialalista.env
chmod 0640 /etc/bialalista/bialalista.env

"${SRC_DIR}/scripts/deploy-linux.sh" install

cat >/usr/local/bin/bialalista-update <<UPDATE_EOF
#!/usr/bin/env bash
set -Eeuo pipefail
git -C "${SRC_DIR}" pull --ff-only
"${SRC_DIR}/scripts/deploy-linux.sh" update
UPDATE_EOF
chmod 0755 /usr/local/bin/bialalista-update
CT_EOF

  local ct_ip=""
  ct_ip="$(pct exec "${ctid}" -- hostname -I 2>/dev/null | awk '{print $1}' || true)"

  CREATED_CTID=""
  cat <<EOF

${GN}============================================================${CL}
${GN}  Instalacja zakończona sukcesem!${CL}
${GN}============================================================${CL}
  Kontener LXC:   CT ${ctid} (${hostname})
  Adres API:      http://${ct_ip:-<IP_KONTENERA>}:8080
  Healthcheck:    http://${ct_ip:-<IP_KONTENERA>}:8080/healthz
  Konfiguracja:   /etc/bialalista/bialalista.env (wewnątrz CT)
  Aktualizacja:   pct exec ${ctid} -- bialalista-update
  Logi:           pct exec ${ctid} -- journalctl -u ${APP_NAME} -f
EOF

  if [[ -n "${generated_key}" ]]; then
    cat <<EOF
  Wygenerowany CLIENT_QUOTAS:
    ${YW}${client_quotas}${CL}
EOF
  fi
}

main "$@"
