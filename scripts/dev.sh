#!/usr/bin/env bash
# LocalDMS – Entwicklungsumgebung: PostgreSQL im Container, Web und Worker direkt per „dotnet run“.
# Nutzt ein eigenes Compose-Projekt (localdms-dev) mit eigener Datenbank – eine Produktivinstallation bleibt unberührt.
set -euo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

usage() {
  cat <<'EOF'
Verwendung: ./scripts/dev.sh [Befehl]

Befehle:
  run       (Standard) Datenbank starten, bauen, Web und Worker lokal starten (Strg+C beendet beide)
  db        Nur die Entwicklungsdatenbank starten (z. B. zum Debuggen aus der IDE)
  down      Entwicklungsdatenbank stoppen (Daten bleiben erhalten)
  reset     Entwicklungsdatenbank und .dev/-Daten löschen

Umgebungsvariablen: DMS_DEV_PORT (Web, Standard 5080), DMS_DEV_DB_PORT (Datenbank, Standard 54329)
Laufzeitdaten liegen unter .dev/ (data, sources, inbox, Logs).
EOF
}

command="${1:-run}"
dev_dir="$DMS_ROOT/.dev"
db_port="${DMS_DEV_DB_PORT:-54329}"
web_port="${DMS_DEV_PORT:-5080}"

# Feste Entwicklungszugangsdaten passend zu appsettings.Development.json (nur an 127.0.0.1 gebunden).
export POSTGRES_USER=dms POSTGRES_DB=dms POSTGRES_PASSWORD=dms DMS_DB_HOST_PORT="$db_port"
dev_compose() {
  docker compose --project-name localdms-dev --project-directory "$DMS_ROOT" \
    -f "$DMS_ROOT/docker-compose.yml" -f "$DMS_ROOT/docker-compose.dev.yml" "$@"
}

start_db() {
  dms_require_docker
  dev_compose up -d postgres >/dev/null
  local i
  for ((i = 0; i < 90; i++)); do
    if dev_compose exec -T postgres pg_isready -U dms -d dms >/dev/null 2>&1; then
      ok "Entwicklungsdatenbank bereit: Host=127.0.0.1;Port=$db_port;Database=dms;Username=dms;Password=dms"
      return 0
    fi
    sleep 1
  done
  die "Die Entwicklungsdatenbank startet nicht – docker compose -p localdms-dev logs postgres"
}

case "$command" in
  -h|--help|help) usage; exit 0 ;;
  db) start_db; exit 0 ;;
  down) dev_compose stop postgres; exit 0 ;;
  reset)
    confirm "Entwicklungsdatenbank und $dev_dir/data wirklich löschen?" || die "Abgebrochen."
    dev_compose down -v --remove-orphans
    rm -rf -- "$dev_dir/data" "$dev_dir/inbox"
    ok "Zurückgesetzt."
    exit 0 ;;
  run) ;;
  *) usage >&2; die "Unbekannter Befehl: $command" ;;
esac

command -v dotnet >/dev/null 2>&1 || die "Das .NET SDK 10 wird benötigt (https://dot.net) – dotnet ist nicht im PATH."
start_db

mkdir -p "$dev_dir/data" "$dev_dir/sources" "$dev_dir/inbox"
export DOTNET_ENVIRONMENT=Development ASPNETCORE_ENVIRONMENT=Development DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export ConnectionStrings__Dms="Host=127.0.0.1;Port=$db_port;Database=dms;Username=dms;Password=dms"
export Storage__DataRoot="$dev_dir/data" Storage__SourcesPath="$dev_dir/sources" Storage__InboxPath="$dev_dir/inbox"
export Worker__HeartbeatFile="$dev_dir/worker-heartbeat"

step "Bauen"
dotnet build "$DMS_ROOT/Dms.slnx" --nologo -v quiet -clp:ErrorsOnly
ok "Build erfolgreich."

step "Web (http://127.0.0.1:$web_port) und Worker starten – Logs: .dev/web.log, .dev/worker.log – Strg+C beendet"
trap 'trap - INT TERM EXIT; kill 0 2>/dev/null || true' INT TERM EXIT
dotnet run --project "$DMS_ROOT/src/Dms.Worker" --no-build 2>&1 | tee "$dev_dir/worker.log" | sed -u 's/^/[worker] /' &
ASPNETCORE_URLS="http://127.0.0.1:$web_port" dotnet run --project "$DMS_ROOT/src/Dms.Web" --no-build --no-launch-profile 2>&1 \
  | tee "$dev_dir/web.log" | sed -u 's/^/[web]    /' &
wait
