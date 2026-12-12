#!/usr/bin/env bash
# Gemeinsame Hilfsfunktionen der LocalDMS-Betriebsskripte (wird per „source“ eingebunden, nicht direkt ausführen).
# Liest die Konfiguration aus .env (bzw. DMS_ENV_FILE), ohne die Datei als Shell-Code auszuführen.

DMS_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DMS_ENV_FILE="${DMS_ENV_FILE:-$DMS_ROOT/.env}"
[[ "$DMS_ENV_FILE" == /* ]] || DMS_ENV_FILE="$PWD/$DMS_ENV_FILE"

if [[ -t 1 && -z "${NO_COLOR:-}" ]]; then
  C_RED=$'\e[31m' C_GREEN=$'\e[32m' C_YELLOW=$'\e[33m' C_BOLD=$'\e[1m' C_RESET=$'\e[0m'
else
  C_RED='' C_GREEN='' C_YELLOW='' C_BOLD='' C_RESET=''
fi

# Zeitstempel nur, wenn die Ausgabe in eine Datei geht (z. B. Cron-Log).
_ts() { [[ -t 1 ]] || printf '%s ' "$(date '+%Y-%m-%d %H:%M:%S')"; }
info() { printf '%s%s\n' "$(_ts)" "$*"; }
ok()   { printf '%s%s✔%s %s\n' "$(_ts)" "$C_GREEN" "$C_RESET" "$*"; }
warn() { printf '%s%s⚠ %s%s\n' "$(_ts)" "$C_YELLOW" "$*" "$C_RESET" >&2; }
fail() { printf '%s%s✖ %s%s\n' "$(_ts)" "$C_RED" "$*" "$C_RESET" >&2; }
die()  { fail "$*"; exit 1; }
step() { printf '\n%s%s==> %s%s\n' "$(_ts)" "$C_BOLD" "$*" "$C_RESET"; }

# Liest KEY=VALUE-Zeilen aus .env. Bereits gesetzte Umgebungsvariablen haben Vorrang (wie bei Docker Compose).
dms_load_env() {
  [[ -f "$DMS_ENV_FILE" ]] || return 0
  local line key value
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%$'\r'}"
    [[ "$line" =~ ^[[:space:]]*(#|$) ]] && continue
    [[ "$line" =~ ^[[:space:]]*(export[[:space:]]+)?([A-Za-z_][A-Za-z0-9_]*)[[:space:]]*=[[:space:]]*(.*)$ ]] || continue
    key="${BASH_REMATCH[2]}"
    value="${BASH_REMATCH[3]}"
    if [[ "$value" =~ ^\"(.*)\"$ || "$value" =~ ^\'(.*)\'$ ]]; then
      value="${BASH_REMATCH[1]}"
    else
      value="${value%% #*}"
      value="${value%"${value##*[![:space:]]}"}"
    fi
    [[ -v $key ]] && continue
    printf -v "$key" '%s' "$value"
    export "${key?}"
  done < "$DMS_ENV_FILE"
}

# Pfadangaben aus .env sind – wie bei Docker Compose – relativ zum Projektordner.
dms_abs_path() {
  local path="$1"
  # shellcheck disable=SC2088  # Eine literale Tilde aus .env wird bewusst selbst aufgelöst.
  case "$path" in
    "~") path="$HOME" ;;
    "~/"*) path="$HOME/${path#\~/}" ;;
    /*) ;;
    *) path="$DMS_ROOT/${path#./}" ;;
  esac
  printf '%s' "${path%/}"
}

dms_require_docker() {
  command -v docker >/dev/null 2>&1 || die "Docker ist nicht installiert. Anleitung: https://docs.docker.com/engine/install/"
  docker compose version >/dev/null 2>&1 || die "Docker Compose v2 fehlt (Befehl „docker compose“). Bitte das Paket docker-compose-plugin installieren."
  docker info >/dev/null 2>&1 || die "Docker ist nicht erreichbar. Läuft der Docker-Dienst, und darf Ihr Benutzer Docker verwenden?
   Tipp: sudo usermod -aG docker \$USER   (danach ab- und wieder anmelden) – oder das Skript mit sudo starten."
}

# docker compose im Projektordner mit der gewählten .env-Datei.
dms_compose() {
  local args=()
  [[ -f "$DMS_ENV_FILE" ]] && args+=(--env-file "$DMS_ENV_FILE")
  (cd "$DMS_ROOT" && docker compose ${args[@]+"${args[@]}"} "$@")
}

dms_service_running() {
  dms_compose ps --status running --services 2>/dev/null | grep -qx "$1"
}

# Gesundheitsstatus eines Dienstes laut Docker: healthy, unhealthy, starting, running (ohne Healthcheck) oder leer.
dms_service_health() {
  local id
  id="$(dms_compose ps -q "$1" 2>/dev/null | head -n 1)"
  [[ -n "$id" ]] || return 0
  docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$id" 2>/dev/null || true
}

dms_wait_for_postgres() {
  local timeout="${1:-120}" waited=0
  until dms_compose exec -T postgres sh -c 'pg_isready -q -U "$POSTGRES_USER" -d postgres' >/dev/null 2>&1; do
    (( waited >= timeout )) && return 1
    sleep 2
    waited=$((waited + 2))
  done
}

# Führt SQL in der Datenbank aus (Ausgabe unformatiert, eine Zeile pro Datensatz).
dms_psql() {
  local db="$1"
  shift
  dms_compose exec -T -e PGDB="$db" postgres sh -c 'psql -X -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "${PGDB:-$POSTGRES_DB}" -At "$@"' sh "$@"
}

json_escape() {
  local s="$1"
  s="${s//\\/\\\\}"
  s="${s//\"/\\\"}"
  s="${s//$'\n'/\\n}"
  s="${s//$'\r'/}"
  s="${s//$'\t'/\\t}"
  printf '%s' "$s"
}

human_size() {
  local bytes="${1:-0}"
  if command -v numfmt >/dev/null 2>&1; then
    numfmt --to=iec-i --suffix=B --format='%.1f' "$bytes" 2>/dev/null || printf '%s B' "$bytes"
  else
    printf '%s B' "$bytes"
  fi
}

confirm() {
  local prompt="$1" answer
  [[ -t 0 ]] || return 1
  read -r -p "$prompt [j/N] " answer
  [[ "$answer" =~ ^([jJyY]|ja|Ja|JA|yes)$ ]]
}

# Verhindert, dass Sicherung, Wiederherstellung und Aktualisierung gleichzeitig laufen (z. B. Cron und Handarbeit).
dms_lock() {
  [[ -n "${DMS_LOCK_HELD:-}" ]] && return 0
  local lock="$DMS_ROOT/.maintenance.lock"
  [[ -e "$lock" ]] || : > "$lock" 2>/dev/null || true
  if ! command -v flock >/dev/null 2>&1 || [[ ! -r "$lock" ]]; then
    return 0
  fi
  exec 9<"$lock"
  flock -n 9 || die "Es läuft bereits eine Sicherung, Wiederherstellung oder Aktualisierung (Sperrdatei $lock)."
  export DMS_LOCK_HELD=1
}

# Neueste vollständige Sicherung in einem Ordner (leer, wenn keine vorhanden).
dms_latest_backup() {
  local dir="$1" name
  [[ -d "$dir" ]] || return 0
  name="$(find "$dir" -mindepth 1 -maxdepth 1 -type d -name 'localdms-[0-9]*' ! -name '*.partial' -printf '%f\n' 2>/dev/null | sort -r | head -n 1)"
  [[ -n "$name" ]] && printf '%s/%s' "$dir" "$name"
  return 0
}
