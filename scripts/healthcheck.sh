#!/usr/bin/env bash
# LocalDMS – Zustandsprüfung: Container, Weboberfläche, Datenbank, Worker, Ollama, Speicherplatz, Sicherung.
# Exit-Code: 0 = alles in Ordnung, 1 = Warnungen, 2 = Fehler.
set -euo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

usage() {
  cat <<'EOF'
Verwendung: ./scripts/healthcheck.sh [Optionen]

Prüft, ob LocalDMS vollständig läuft, und gibt Hinweise zur Behebung.

Optionen:
  --wait SEKUNDEN   Zuerst bis zu SEKUNDEN warten, bis Web und Worker bereit sind (z. B. nach dem Start).
  --quiet           Nur Warnungen und Fehler ausgeben.
  -h, --help        Diese Hilfe.

Exit-Code: 0 = in Ordnung, 1 = Warnungen, 2 = Fehler (geeignet für Monitoring/Cron).
EOF
}

wait_seconds=0 quiet=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --wait) wait_seconds="${2:?--wait erwartet Sekunden}"; shift 2 ;;
    --quiet) quiet=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; die "Unbekannte Option: $1" ;;
  esac
done
[[ "$wait_seconds" =~ ^[0-9]+$ ]] || die "--wait erwartet eine Zahl."

dms_require_docker
dms_load_env

warnings=0 errors=0
good() { [[ $quiet -eq 1 ]] || ok "$*"; }
problem() { warn "$*"; warnings=$((warnings + 1)); }
broken() { fail "$*"; errors=$((errors + 1)); }

if (( wait_seconds > 0 )); then
  deadline=$((SECONDS + wait_seconds))
  [[ $quiet -eq 1 ]] || info "Warte bis zu ${wait_seconds}s auf Web und Worker …"
  while (( SECONDS < deadline )); do
    web_state="$(dms_service_health web)"
    worker_state="$(dms_service_health worker)"
    [[ "$web_state" == "healthy" && "$worker_state" == "healthy" ]] && break
    if [[ "$web_state" =~ ^(exited|dead)$ || "$worker_state" =~ ^(exited|dead)$ ]]; then
      break
    fi
    sleep 5
  done
fi

[[ $quiet -eq 1 ]] || step "Container"
services="$(dms_compose config --services 2>/dev/null)" || { broken "Compose-Konfiguration ungültig – bitte .env prüfen (docker compose config)."; exit 2; }
for service in $services; do
  state="$(dms_service_health "$service")"
  case "$state" in
    healthy|running) good "$service: $state" ;;
    starting) problem "$service: startet noch – in einigen Sekunden erneut prüfen." ;;
    "") broken "$service: nicht gestartet – starten mit: docker compose up -d" ;;
    unhealthy) broken "$service: unhealthy – Details: docker compose logs --tail 100 $service" ;;
    *) broken "$service: $state – Details: docker compose logs --tail 100 $service" ;;
  esac
done

if dms_service_running postgres; then
  if dms_compose exec -T postgres sh -c 'pg_isready -q -U "$POSTGRES_USER" -d "$POSTGRES_DB"' >/dev/null 2>&1; then
    good "Datenbank nimmt Verbindungen an."
  else
    broken "Datenbank antwortet nicht (pg_isready)."
  fi
fi

[[ $quiet -eq 1 ]] || step "Weboberfläche"
http_port="${DMS_HTTP_PORT:-8080}"
bind="${DMS_BIND_ADDRESS:-0.0.0.0}"
if dms_service_running web; then
  if dms_compose exec -T web sh -c 'curl -fsS --max-time 5 -o /dev/null "$DMS_HEALTHCHECK_URL"' >/dev/null 2>&1; then
    good "Anwendung antwortet (/health)."
  else
    broken "Die Anwendung antwortet nicht – Details: docker compose logs --tail 100 web"
  fi
  host_url="http://127.0.0.1:$http_port/health"
  [[ "$bind" == "0.0.0.0" || "$bind" == "::" || "$bind" == "127.0.0.1" ]] || host_url="http://$bind:$http_port/health"
  if command -v curl >/dev/null 2>&1; then
    if curl -fsS --max-time 5 -o /dev/null "$host_url" 2>/dev/null; then
      good "Erreichbar unter ${host_url%/health}"
    else
      problem "Vom Host aus nicht erreichbar: ${host_url%/health} – Port belegt oder Firewall? (docker compose ps)"
    fi
  fi
  if [[ $quiet -eq 0 ]]; then
    # Bis zur Ersteinrichtung existiert der Einrichtungscode (Datei im Datenordner, notfalls aus dem Container lesen).
    setup_code="$(tr -cd 'A-Z0-9-' 2>/dev/null <"$(dms_abs_path "${DMS_DATA_DIR:-./data}")/setup-token" || true)"
    [[ -n "$setup_code" ]] || setup_code="$(dms_compose exec -T web sh -c 'cat "${Storage__DataRoot:-/data}/setup-token" 2>/dev/null' 2>/dev/null | tr -cd 'A-Z0-9-' || true)"
    [[ -z "$setup_code" ]] || info "   Ersteinrichtung ausstehend – im Browser öffnen: ${host_url%/health}/Setup?token=$setup_code"
  fi
fi

[[ $quiet -eq 1 ]] || step "Verarbeitung und KI"
if dms_service_running postgres; then
  jobs="$(dms_psql "" -c "select count(*) filter (where status in (0, 1)), count(*) filter (where status = 3) from processing_jobs" 2>/dev/null || true)"
  if [[ "$jobs" =~ ^([0-9]+)\|([0-9]+)$ ]]; then
    good "Warteschlange: ${BASH_REMATCH[1]} offen"
    (( BASH_REMATCH[2] == 0 )) || problem "${BASH_REMATCH[2]} fehlgeschlagene Verarbeitungsschritte – in der Oberfläche unter „Verarbeitung“ prüfen und ggf. erneut starten."
  fi
  ui_ollama="$(dms_psql "" -c "select value->'ollama'->>'baseUrl' from application_settings where key = 'settings.overrides'" 2>/dev/null || true)"
fi
if dms_service_running worker; then
  # Adresse aus der Oberfläche hat Vorrang vor der Umgebungsvariable.
  if ollama_json="$(dms_compose exec -T -e UI_OLLAMA="${ui_ollama:-}" worker sh -c 'url="${UI_OLLAMA:-$Ollama__BaseUrl}"; curl -fsS --max-time 5 "${url%/}/api/version"' 2>/dev/null)"; then
    version="$(sed -n 's/.*"version":"\([^"]*\)".*/\1/p' <<<"$ollama_json")"
    good "Ollama erreichbar${version:+ (Version $version)}."
  else
    problem "Ollama ist aus dem Worker nicht erreichbar (${ui_ollama:-Adresse aus .env}). Ohne Ollama laufen Import, OCR und Volltextsuche weiter; KI-Analyse und semantische Suche warten.
   Prüfen: Einstellungen → Allgemein → Ollama-Verbindung bzw. OLLAMA_BASE_URL in .env und docs/ANLEITUNG-START-UND-NUTZUNG.md (Abschnitt Ollama)."
  fi
fi

[[ $quiet -eq 1 ]] || step "Speicher und Sicherung"
data_path="$(dms_abs_path "${DMS_DATA_DIR:-./data}")"
if [[ -d "$data_path" ]]; then
  read -r size_kb avail_kb < <(df -Pk "$data_path" | awk 'NR == 2 { print $2, $4 }')
  avail_bytes=$((avail_kb * 1024))
  percent=$(( size_kb > 0 ? avail_kb * 100 / size_kb : 100 ))
  if (( avail_bytes < 5 * 1024 * 1024 * 1024 || percent < 5 )); then
    problem "Wenig freier Speicher im Datenordner: $(human_size "$avail_bytes") frei ($percent %)."
  else
    good "Datenordner: $(human_size "$avail_bytes") frei ($percent %)."
  fi
  status_file="$data_path/backup-status.json"
  if [[ -r "$status_file" ]]; then
    status_field() { sed -n "s/.*\"$1\"[[:space:]]*:[[:space:]]*\"\([^\"]*\)\".*/\1/p" "$status_file" | head -n 1; }
    status="$(status_field status)"
    started="$(status_field startedAt)"
    last_success="$(status_field lastSuccessAt)"
    if [[ -z "$last_success" && "$status" == "success" ]]; then last_success="$(status_field finishedAt)"; fi
    age_days=""
    if [[ -n "$last_success" ]] && epoch="$(date -d "$last_success" +%s 2>/dev/null)"; then
      age_days=$(( ($(date +%s) - epoch) / 86400 ))
    fi
    case "$status" in
      success) ;;
      running) good "Sicherung läuft seit ${started}." ;;
      failed) problem "Die letzte Sicherung ist fehlgeschlagen (gestartet ${started}) – Details in $status_file bzw. im Backup-Log." ;;
      *) problem "Sicherungsstatus unbekannt ($status_file)." ;;
    esac
    if [[ -z "$age_days" ]]; then
      problem "Es gibt noch keine erfolgreiche Sicherung – ./scripts/backup.sh ausführen."
    elif (( age_days > 7 )); then
      problem "Letzte erfolgreiche Sicherung ist $age_days Tage alt – ./scripts/backup.sh ausführen bzw. Cron prüfen."
    else
      good "Letzte erfolgreiche Sicherung: ${last_success}."
    fi
  else
    problem "Noch keine Sicherung erstellt – ./scripts/backup.sh (Anleitung: docs/ANLEITUNG-START-UND-NUTZUNG.md)."
  fi
else
  broken "Datenordner fehlt: $data_path"
fi

if (( errors > 0 )); then
  [[ $quiet -eq 1 ]] || printf '\n'
  fail "$errors Fehler, $warnings Warnungen."
  exit 2
elif (( warnings > 0 )); then
  [[ $quiet -eq 1 ]] || { printf '\n'; warn "$warnings Warnungen."; }
  exit 1
fi
[[ $quiet -eq 1 ]] || { printf '\n'; ok "Alles in Ordnung."; }
exit 0
