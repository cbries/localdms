#!/usr/bin/env bash
# LocalDMS – Ersteinrichtung und Start.
# Erzeugt .env (mit sicherem Zufallspasswort), erkennt Ollama und SELinux, legt die Ordner an und startet die Container.
set -euo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

usage() {
  cat <<'EOF'
Verwendung: ./scripts/install.sh [Optionen]

Richtet LocalDMS ein und startet es. Mehrfach ausführbar: eine vorhandene .env bleibt unverändert.

Optionen:
  --data DIR        Datenordner (Standard: ./data). Hier liegen Originale, OCR-PDFs, Vorschauen und der Eingang.
  --sources DIR     Ihr Archivordner, wird nur lesend eingebunden (Standard: ./sources), z. B. ein NAS-Mount.
  --port N          Port der Weboberfläche (Standard: 8080).
  --local-only      Weboberfläche nur auf diesem Rechner erreichbar machen (127.0.0.1 statt Heimnetz).
  --ollama MODUS    auto (Standard) | host | container | gpu | URL, z. B. http://192.168.1.50:11434
                      auto       erkennt ein laufendes Ollama auf diesem Rechner, sonst eigener Ollama-Container
                      host       Ollama auf diesem Rechner verwenden
                      container  eigenen Ollama-Container mitstarten (CPU)
                      gpu        eigenen Ollama-Container mit NVIDIA-GPU mitstarten
  --no-start        Nur konfigurieren, nicht starten (z. B. vor einer Wiederherstellung auf neuem Host).
  --force           Vorhandene .env neu erzeugen (das Datenbankpasswort wird übernommen, alte Datei gesichert).
  -h, --help        Diese Hilfe.
EOF
}

data_dir="" sources_dir="" port="" bind_address="" ollama_mode="auto" start=1 force=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --data) data_dir="${2:?--data erwartet einen Ordner}"; shift 2 ;;
    --sources) sources_dir="${2:?--sources erwartet einen Ordner}"; shift 2 ;;
    --port) port="${2:?--port erwartet eine Zahl}"; shift 2 ;;
    --local-only) bind_address="127.0.0.1"; shift ;;
    --ollama) ollama_mode="${2:?--ollama erwartet auto, host, container, gpu oder eine URL}"; shift 2 ;;
    --no-start) start=0; shift ;;
    --force) force=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; die "Unbekannte Option: $1" ;;
  esac
done
[[ -z "$port" || "$port" =~ ^[0-9]+$ && "$port" -ge 1 && "$port" -le 65535 ]] || die "Ungültiger Port: $port"

step "Voraussetzungen prüfen"
dms_require_docker
compose_version="$(docker compose version --short 2>/dev/null | sed 's/^v//')"
if ! printf '%s\n%s\n' "2.24.0" "$compose_version" | sort -V -C; then
  die "Docker Compose $compose_version ist zu alt – benötigt wird mindestens 2.24 (Paket docker-compose-plugin aktualisieren)."
fi
ok "Docker $(docker version --format '{{.Server.Version}}' 2>/dev/null), Compose $compose_version"
[[ -f "$DMS_ROOT/docker-compose.yml" ]] || die "docker-compose.yml nicht gefunden – bitte das Skript aus dem LocalDMS-Ordner starten."

# Benutzer, unter dem Web und Worker laufen: der aufrufende Benutzer (auch bei sudo).
run_uid="$(id -u)" run_gid="$(id -g)"
if [[ "$run_uid" == 0 ]]; then
  if [[ -n "${SUDO_UID:-}" && "${SUDO_UID}" != 0 ]]; then
    run_uid="$SUDO_UID" run_gid="${SUDO_GID:-$SUDO_UID}"
  elif [[ -n "$data_dir" && -d "$data_dir" && "$(stat -c %u "$data_dir")" != 0 ]]; then
    run_uid="$(stat -c %u "$data_dir")" run_gid="$(stat -c %g "$data_dir")"
  else
    run_uid=1000 run_gid=1000
    warn "Als root ausgeführt: Web und Worker laufen mit UID/GID 1000 (änderbar über DMS_UID/DMS_GID in .env)."
  fi
fi

listening_on() { command -v ss >/dev/null 2>&1 && ss -Hltn "sport = :$1" 2>/dev/null | awk '{print $4}'; }

# Liefert: loopback (nur 127.0.0.1), network (alle Schnittstellen) oder none.
detect_host_ollama() {
  local addresses
  addresses="$(listening_on 11434 || true)"
  if [[ -z "$addresses" ]]; then
    if curl -fsS --max-time 2 http://127.0.0.1:11434/api/version >/dev/null 2>&1; then echo loopback; else echo none; fi
    return
  fi
  if grep -qvE '^(127\.[0-9.]+|\[::1\]|::1):' <<<"$addresses"; then echo network; else echo loopback; fi
}

# Freier Host-Port für PostgreSQL im Host-Netzwerk-Modus (der eigene, bereits laufende Container zählt als frei).
free_db_port() {
  local port="${1:-54329}" own=""
  own="$(dms_compose port postgres 5432 2>/dev/null | sed -n 's/.*:\([0-9]*\)$/\1/p' | head -n 1 || true)"
  while [[ -n "$(listening_on "$port" || true)" && "$port" != "$own" ]]; do
    port=$((port + 1))
  done
  printf '%s' "$port"
}

has_nvidia_runtime() {
  docker info --format '{{json .Runtimes}}' 2>/dev/null | grep -q nvidia \
    || docker info --format '{{json .CDISpecDirs}} {{json .DiscoveredDevices}}' 2>/dev/null | grep -q 'nvidia.com/gpu'
}

env_set() {
  local file="$1"
  KEY="$2" VALUE="$3" awk '
    BEGIN { key = ENVIRON["KEY"]; value = ENVIRON["VALUE"]; done = 0 }
    !done && $0 ~ ("^[#[:space:]]*" key "=") { print key "=" value; done = 1; next }
    { print }
    END { if (!done) print key "=" value }
  ' "$file" > "$file.tmp"
  mv "$file.tmp" "$file"
}

env_get() {
  [[ -f "$1" ]] || return 0
  awk -F= -v k="$2" '$1 == k { sub(/^[^=]*=/, ""); print; exit }' "$1"
}

new_password() {
  local pw=""
  while [[ ${#pw} -lt 32 ]]; do
    pw+="$(head -c 64 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')"
  done
  printf '%s' "${pw:0:32}"
}

env_file="$DMS_ENV_FILE"
if [[ -f "$env_file" && $force -eq 0 ]]; then
  step "Vorhandene Konfiguration verwenden"
  ok "$env_file bleibt unverändert (neu erzeugen mit --force)."
  [[ -z "$data_dir$sources_dir$port$bind_address" && "$ollama_mode" == "auto" ]] \
    || warn "Die Optionen --data/--sources/--port/--local-only/--ollama wirken nur beim Erzeugen der .env – bitte .env direkt anpassen oder --force verwenden."
else
  step "Konfiguration erstellen"
  [[ -f "$DMS_ROOT/.env.example" ]] || die ".env.example fehlt."
  password=""
  if [[ -f "$env_file" ]]; then
    password="$(env_get "$env_file" POSTGRES_PASSWORD)"
    backup_copy="$env_file.bak-$(date +%Y%m%d-%H%M%S)"
    cp -p "$env_file" "$backup_copy"
    ok "Bisherige Konfiguration gesichert: $backup_copy"
  fi
  [[ -n "$password" ]] || password="$(new_password)"

  compose_files="docker-compose.yml"
  ollama_url=""
  case "$ollama_mode" in
    auto|host)
      case "$(detect_host_ollama)" in
        loopback)
          compose_files+=":docker-compose.hostnet.yml"
          ok "Ollama auf diesem Rechner gefunden (nur lokal erreichbar) → Web und Worker nutzen das Host-Netzwerk." ;;
        network)
          ok "Ollama auf diesem Rechner gefunden → Zugriff über host.docker.internal." ;;
        none)
          if [[ "$ollama_mode" == "host" ]]; then
            warn "Auf diesem Rechner läuft (noch) kein Ollama. Es wird unter host.docker.internal:11434 erwartet."
          elif has_nvidia_runtime; then
            compose_files+=":docker-compose.ollama.yml:docker-compose.gpu.yml:docker-compose.gpu-monitor.yml"
            ok "Kein Ollama gefunden → eigener Ollama-Container mit NVIDIA-GPU und GPU-Messwerten wird mitgestartet."
          else
            compose_files+=":docker-compose.ollama.yml"
            ok "Kein Ollama gefunden → eigener Ollama-Container wird mitgestartet (CPU)."
          fi
          [[ "$ollama_mode" == "host" ]] || info "   Ollama läuft auf einem anderen Rechner? Dann: ./scripts/install.sh --force --ollama http://<rechner>:11434" ;;
      esac ;;
    container)
      compose_files+=":docker-compose.ollama.yml"
      ok "Eigener Ollama-Container (CPU)." ;;
    gpu)
      has_nvidia_runtime || warn "Keine NVIDIA-Container-Runtime erkannt – bitte NVIDIA Container Toolkit installieren (siehe Anleitung)."
      compose_files+=":docker-compose.ollama.yml:docker-compose.gpu.yml:docker-compose.gpu-monitor.yml"
      ok "Eigener Ollama-Container mit NVIDIA-GPU und GPU-Messwerten." ;;
    http://*|https://*)
      ollama_url="${ollama_mode%/}"
      ok "Ollama unter $ollama_url." ;;
    *) die "Unbekannter Ollama-Modus: $ollama_mode (auto, host, container, gpu oder URL)" ;;
  esac

  if command -v getenforce >/dev/null 2>&1 && [[ "$(getenforce 2>/dev/null)" == "Enforcing" ]]; then
    compose_files+=":docker-compose.selinux.yml"
    ok "SELinux aktiv → Archivordner werden gelesen, ohne ihre SELinux-Labels zu verändern."
  fi

  tmp_env="$(mktemp "$DMS_ROOT/.env.XXXXXX")"
  cp "$DMS_ROOT/.env.example" "$tmp_env"
  env_set "$tmp_env" COMPOSE_FILE "$compose_files"
  env_set "$tmp_env" POSTGRES_PASSWORD "$password"
  env_set "$tmp_env" DMS_UID "$run_uid"
  env_set "$tmp_env" DMS_GID "$run_gid"
  [[ -n "$data_dir" ]] && env_set "$tmp_env" DMS_DATA_DIR "$data_dir"
  [[ -n "$sources_dir" ]] && env_set "$tmp_env" DMS_SOURCES_DIR "$sources_dir"
  [[ -n "$port" ]] && env_set "$tmp_env" DMS_HTTP_PORT "$port"
  [[ -n "$bind_address" ]] && env_set "$tmp_env" DMS_BIND_ADDRESS "$bind_address"
  [[ -n "$ollama_url" ]] && env_set "$tmp_env" OLLAMA_BASE_URL "$ollama_url"
  if [[ "$compose_files" == *hostnet* ]]; then
    db_port="$(free_db_port "$(env_get "$env_file" DMS_DB_HOST_PORT)")"
    env_set "$tmp_env" DMS_DB_HOST_PORT "$db_port"
    [[ "$db_port" == 54329 ]] || ok "Port 54329 ist belegt → PostgreSQL wird lokal auf 127.0.0.1:$db_port bereitgestellt."
  fi
  chmod 600 "$tmp_env"
  mv "$tmp_env" "$env_file"
  [[ "$(id -u)" == 0 && "$run_uid" != 0 ]] && chown "$run_uid:$run_gid" "$env_file"
  ok "Konfiguration geschrieben: $env_file (enthält das Datenbankpasswort – Rechte 600)"
fi

dms_load_env
data_path="$(dms_abs_path "${DMS_DATA_DIR:-./data}")"
sources_path="$(dms_abs_path "${DMS_SOURCES_DIR:-./sources}")"
uid="${DMS_UID:-1000}" gid="${DMS_GID:-1000}"

step "Ordner vorbereiten"
for dir in "$data_path" "$sources_path"; do
  if [[ ! -d "$dir" ]]; then
    mkdir -p "$dir"
    [[ "$(id -u)" == 0 ]] && chown "$uid:$gid" "$dir"
    ok "Angelegt: $dir"
  fi
done
owner="$(stat -c %u "$data_path")"
if [[ "$owner" != "$uid" ]]; then
  if [[ "$(id -u)" == 0 ]]; then
    chown "$uid:$gid" "$data_path"
    ok "Datenordner an UID $uid übergeben: $data_path"
  else
    warn "Der Datenordner $data_path gehört UID $owner, die Container laufen als UID $uid.
   Bitte anpassen:  sudo chown -R $uid:$gid \"$data_path\"   (oder DMS_UID/DMS_GID in .env ändern)"
  fi
fi
ok "Daten:  $data_path"
ok "Archiv: $sources_path (nur lesend als /sources eingebunden)"
if [[ ! -r "$sources_path" || ! -x "$sources_path" ]]; then
  warn "Der Archivordner ist für diesen Benutzer nicht lesbar – bitte Rechte prüfen."
fi

step "Konfiguration prüfen"
dms_compose config -q || die "Die Compose-Konfiguration ist ungültig (siehe Meldung oben)."
ok "Compose-Dateien: ${COMPOSE_FILE:-docker-compose.yml}"

http_port="${DMS_HTTP_PORT:-8080}"
bind="${DMS_BIND_ADDRESS:-0.0.0.0}"

if [[ $start -eq 0 ]]; then
  info ""
  ok "Eingerichtet. Starten mit:  docker compose up -d --build"
  exit 0
fi

if ! dms_service_running web && [[ -n "$(listening_on "$http_port" || true)" ]]; then
  die "Port $http_port ist bereits belegt. Anderen Port wählen: DMS_HTTP_PORT in .env ändern (oder ./scripts/install.sh --force --port 8090)."
fi
if [[ "${COMPOSE_FILE:-}" == *hostnet* ]] && ! dms_service_running postgres \
  && [[ -n "$(listening_on "${DMS_DB_HOST_PORT:-54329}" || true)" ]]; then
  die "Port ${DMS_DB_HOST_PORT:-54329} (PostgreSQL, nur lokal) ist bereits belegt. Bitte DMS_DB_HOST_PORT in .env auf einen freien Port ändern."
fi

step "Images bauen und Container starten (beim ersten Mal einige Minuten)"
export DMS_SOURCE_REVISION="${DMS_SOURCE_REVISION:-$(git -C "$DMS_ROOT" rev-parse --short HEAD 2>/dev/null || true)}"
dms_compose up -d --build --remove-orphans

step "Auf Betriebsbereitschaft warten"
health=0
"$DMS_ROOT/scripts/healthcheck.sh" --wait 600 --quiet || health=$?
if (( health >= 2 )); then
  "$DMS_ROOT/scripts/healthcheck.sh" || true
  die "LocalDMS ist nicht vollständig gestartet. Details: docker compose logs web worker"
fi
ok "Alle Dienste laufen."
(( health == 0 )) || info "   Die Hinweise oben sind nicht kritisch – Details jederzeit mit ./scripts/healthcheck.sh"

urls=()
if [[ "$bind" == "0.0.0.0" || "$bind" == "::" ]]; then
  while read -r ip; do
    [[ -n "$ip" ]] && urls+=("http://$ip:$http_port")
  done < <(
    if command -v ip >/dev/null 2>&1; then
      ip -4 -o addr show scope global 2>/dev/null | awk '$2 !~ /^(docker|br-|veth|virbr|cni|flannel|podman|tailscale)/ { split($4, a, "/"); print a[1] }' | head -n 3
    else
      hostname -I 2>/dev/null | tr ' ' '\n' | grep -E '^[0-9]+\.' | head -n 3
    fi
  )
  urls+=("http://localhost:$http_port")
else
  urls+=("http://$bind:$http_port")
fi

# Einrichtungscode (nur bis zur Ersteinrichtung vorhanden): schützt vor anderen Geräten im Netz, die die Seite zuerst öffnen.
setup_code=""
token_file="$data_path/setup-token"
if [[ -r "$token_file" ]]; then
  setup_code="$(tr -cd 'A-Z0-9-' <"$token_file" || true)"
else
  setup_code="$(dms_compose exec -T web sh -c 'cat "${Storage__DataRoot:-/data}/setup-token" 2>/dev/null' 2>/dev/null | tr -cd 'A-Z0-9-' || true)"
fi

cat <<EOF

${C_BOLD}LocalDMS läuft.${C_RESET}

  Weboberfläche:  ${urls[*]}
EOF
if [[ -n "$setup_code" ]]; then
  printf '  Einrichtung:    Einen dieser Links öffnen und das Administratorkonto anlegen (Einrichtungscode %s):\n' "$setup_code"
  for url in "${urls[@]}"; do printf '                  %s/Setup?token=%s\n' "$url" "$setup_code"; done
else
  printf '                  Anmeldung mit Ihrem Administratorkonto.\n'
fi
cat <<EOF
  Archiv:         $sources_path  →  in der Oberfläche unter Einstellungen → Quellen als „/sources/…“ hinzufügen
  Eingang:        $data_path/inbox  →  hier abgelegte Dateien werden automatisch übernommen
  KI-Modelle:     Einstellungen → KI-Modelle (empfohlen: gemma4:e4b für Analyse und Bilder, bge-m3 für die semantische Suche)
  Zustand:        ./scripts/healthcheck.sh
  Sicherung:      ./scripts/backup.sh   (täglich per Cron: siehe docs/ANLEITUNG-START-UND-NUTZUNG.md)
EOF
