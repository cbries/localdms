#!/usr/bin/env bash
# HomeDMS – Aktualisierung: Sicherung, neue Images bauen, Container ersetzen, Zustand prüfen.
set -euo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

usage() {
  cat <<'EOF'
Verwendung: ./scripts/update.sh [Optionen]

Aktualisiert HomeDMS auf den Stand dieses Ordners (bzw. mit --pull auf den neuesten Stand aus Git):
  1. Sicherung (scripts/backup.sh)
  2. optional git pull
  3. Images neu bauen (inkl. aktueller Basis-Images mit Sicherheitsupdates) und PostgreSQL-/Ollama-Images aktualisieren
  4. Container ersetzen – Datenbankmigrationen laufen beim Start automatisch
  5. Zustand prüfen und alte HomeDMS-Images entfernen

Optionen:
  --pull          Vorher den neuesten Stand per „git pull --ff-only“ holen
  --no-backup     Ohne vorherige Sicherung (nicht empfohlen)
  -h, --help      Diese Hilfe
EOF
}

pull=0 backup=1
while [[ $# -gt 0 ]]; do
  case "$1" in
    --pull) pull=1; shift ;;
    --no-backup) backup=0; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; die "Unbekannte Option: $1" ;;
  esac
done

dms_require_docker
[[ -f "$DMS_ENV_FILE" ]] || die "Keine .env gefunden – für die Ersteinrichtung bitte ./scripts/install.sh verwenden."
dms_load_env
dms_lock

if (( backup )); then
  if dms_service_running postgres; then
    step "Sicherung vor der Aktualisierung"
    "$DMS_ROOT/scripts/backup.sh"
  else
    warn "Die Datenbank läuft nicht – Sicherung übersprungen."
  fi
fi

if (( pull )); then
  step "Neuesten Stand holen"
  git -C "$DMS_ROOT" pull --ff-only || die "git pull fehlgeschlagen (lokale Änderungen?). Bitte manuell zusammenführen."
fi

step "Images bauen"
export DMS_SOURCE_REVISION="${DMS_SOURCE_REVISION:-$(git -C "$DMS_ROOT" rev-parse --short HEAD 2>/dev/null || true)}"
dms_compose build --pull
dms_compose pull --ignore-buildable --quiet

step "Container ersetzen"
dms_compose up -d --remove-orphans

step "Zustand prüfen"
health=0
"$DMS_ROOT/scripts/healthcheck.sh" --wait 600 || health=$?
(( health < 2 )) || die "Nach der Aktualisierung läuft HomeDMS nicht vollständig. Logs: docker compose logs web worker
   Zurück zum vorherigen Stand: git checkout <vorherige Version> && ./scripts/update.sh --no-backup
   (bei Datenbankproblemen zusätzlich: ./scripts/restore.sh backups/latest)"

step "Aufräumen"
docker image prune -f --filter "label=org.opencontainers.image.vendor=HomeDMS" >/dev/null || true
# Images aus früheren Releases tragen noch das alte Vendor-Label.
docker image prune -f --filter "label=org.opencontainers.image.vendor=LocalDMS" >/dev/null || true
ok "Aktualisierung abgeschlossen."
