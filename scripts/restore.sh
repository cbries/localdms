#!/usr/bin/env bash
# LocalDMS – Wiederherstellung einer Sicherung von scripts/backup.sh (auch auf einem neuen Host).
set -euo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

usage() {
  cat <<'EOF'
Verwendung: ./scripts/restore.sh <sicherung> [Optionen]

Stellt Datenbank und Dateien aus einer Sicherung wieder her, z. B.:
  ./scripts/restore.sh backups/latest
  ./scripts/restore.sh backups/localdms-20250101-020000

Ablauf: Web und Worker stoppen → aktuelle Datenbank vorsorglich sichern (pre-restore-*.dump) → Datenbank ersetzen →
Dateien zurückkopieren (vorhandene Dateien bleiben erhalten) → LocalDMS starten (Migrationen laufen automatisch).

Neuer Host: Repository kopieren, ./scripts/install.sh --no-start ausführen (oder die .env aus der Sicherung
übernehmen lassen), dann dieses Skript aufrufen.

Optionen:
  --yes            Ohne Rückfrage wiederherstellen
  --skip-db        Datenbank nicht zurückspielen
  --skip-files     Dateien nicht zurückspielen
  --no-start       Web und Worker danach nicht starten
  -h, --help       Diese Hilfe
EOF
}

backup="" assume_yes=0 skip_db=0 skip_files=0 start=1
while [[ $# -gt 0 ]]; do
  case "$1" in
    --yes|-y) assume_yes=1; shift ;;
    --skip-db) skip_db=1; shift ;;
    --skip-files) skip_files=1; shift ;;
    --no-start) start=0; shift ;;
    -h|--help) usage; exit 0 ;;
    -*) usage >&2; die "Unbekannte Option: $1" ;;
    *) [[ -z "$backup" ]] || die "Bitte nur eine Sicherung angeben."; backup="$1"; shift ;;
  esac
done
[[ -n "$backup" ]] || { usage >&2; exit 1; }

backup="$(cd "$backup" 2>/dev/null && pwd -P)" || die "Sicherung nicht gefunden: $backup"
[[ -f "$backup/manifest.json" && -f "$backup/database.dump" ]] || die "$backup ist keine LocalDMS-Sicherung (manifest.json/database.dump fehlen)."

dms_require_docker

# Neuer Host ohne .env: Konfiguration aus der Sicherung übernehmen.
if [[ ! -f "$DMS_ENV_FILE" ]]; then
  [[ -f "$backup/env.backup" ]] || die "Keine .env vorhanden. Bitte zuerst ./scripts/install.sh --no-start ausführen."
  warn "Keine .env vorhanden – die Konfiguration aus der Sicherung wird übernommen ($DMS_ENV_FILE)."
  warn "Prüfen Sie danach die Pfade (DMS_DATA_DIR, DMS_SOURCES_DIR) und Benutzer-IDs (DMS_UID/DMS_GID) für diesen Host."
  if [[ $assume_yes -eq 0 ]] && ! confirm "Konfiguration aus der Sicherung übernehmen?"; then
    die "Abgebrochen."
  fi
  install -m 600 "$backup/env.backup" "$DMS_ENV_FILE"
fi
dms_load_env
data_path="$(dms_abs_path "${DMS_DATA_DIR:-./data}")"
backup_root="$(dms_abs_path "${DMS_BACKUP_DIR:-./backups}")"
uid="${DMS_UID:-1000}" gid="${DMS_GID:-1000}"

manifest_value() { sed -n "s/.*\"$1\"[[:space:]]*:[[:space:]]*\"\{0,1\}\([^\",]*\)\"\{0,1\}.*/\1/p" "$backup/manifest.json" | head -n 1; }
created="$(manifest_value createdAt)"
essential="$(manifest_value essential)"
includes_sources="$(manifest_value includesSources)"
last_migration="$(manifest_value lastMigration)"
documents="$(manifest_value documents)"

step "Sicherung prüfen"
expected="$(manifest_value sha256)"
actual="$(sha256sum "$backup/database.dump" | awk '{print $1}')"
[[ -z "$expected" || "$expected" == "$actual" ]] || die "Prüfsumme der Datenbanksicherung stimmt nicht – die Sicherung ist beschädigt."
ok "Sicherung vom ${created:-unbekannt}, ${documents:-?} Dokumente, Prüfsumme in Ordnung."
if [[ -n "$last_migration" && "$last_migration" != "null" ]]; then
  if ! compgen -G "$DMS_ROOT/src/Dms.Infrastructure/Data/Migrations/${last_migration}.cs" >/dev/null; then
    warn "Die Sicherung stammt von einer neueren LocalDMS-Version (Migration $last_migration ist hier unbekannt)."
    warn "Bitte zuerst LocalDMS aktualisieren (git pull, ./scripts/update.sh) und dann wiederherstellen."
    [[ $assume_yes -eq 1 ]] || confirm "Trotzdem fortfahren?" || die "Abgebrochen."
  fi
fi

info ""
info "${C_BOLD}Achtung:${C_RESET} Der aktuelle Stand wird durch die Sicherung ersetzt:"
(( skip_db )) || info "  • Datenbank (alle Metadaten, Benutzer, Einstellungen) – der jetzige Stand wird vorher nach $backup_root gesichert"
(( skip_files )) || info "  • Dateien in $data_path (vorhandene Dateien bleiben erhalten, gleichnamige werden überschrieben)"
if [[ $assume_yes -eq 0 ]] && ! confirm "Wiederherstellung jetzt starten?"; then
  die "Abgebrochen – es wurde nichts verändert."
fi

dms_lock

step "Web und Worker stoppen"
dms_compose stop web worker >/dev/null 2>&1 || true
ok "Gestoppt."

if (( ! skip_db )); then
  step "Datenbank wiederherstellen"
  dms_compose up -d postgres >/dev/null
  dms_wait_for_postgres 180 || die "Die Datenbank startet nicht – docker compose logs postgres"
  db_name="${POSTGRES_DB:-dms}"
  db_user="${POSTGRES_USER:-dms}"
  exists="$(dms_psql postgres -c "select 1 from pg_database where datname = '$db_name'" || true)"
  if [[ "$exists" == "1" ]]; then
    tables="$(dms_psql "" -c "select count(*) from information_schema.tables where table_schema = 'public'" 2>/dev/null || echo 0)"
    if [[ "$tables" != "0" ]]; then
      mkdir -p "$backup_root"
      safety="$backup_root/pre-restore-$(date +%Y%m%d-%H%M%S).dump"
      dms_compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > "$safety"
      chmod 600 "$safety"
      ok "Bisherige Datenbank vorsorglich gesichert: $safety"
    fi
  fi
  dms_psql postgres -c "drop database if exists \"$db_name\" with (force)" >/dev/null
  dms_psql postgres -c "create database \"$db_name\" owner \"$db_user\"" >/dev/null
  dms_compose exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --no-owner --no-privileges --exit-on-error' < "$backup/database.dump"
  restored="$(dms_psql "" -c "select count(*) from documents" 2>/dev/null || echo '?')"
  ok "Datenbank wiederhergestellt ($restored Dokumente)."
fi

if (( ! skip_files )); then
  step "Dateien wiederherstellen"
  mkdir -p "$data_path"
  for area_dir in "$backup/files"/*/; do
    [[ -d "$area_dir" ]] || continue
    area="$(basename "$area_dir")"
    mkdir -p "$data_path/$area"
    if command -v rsync >/dev/null 2>&1; then
      rsync -a --numeric-ids "$area_dir" "$data_path/$area/"
    else
      cp -a "$area_dir." "$data_path/$area/"
    fi
    ok "$area: $(find "$area_dir" -type f | wc -l) Dateien wiederhergestellt"
  done
  if [[ "$(id -u)" == 0 ]]; then
    chown -R "$uid:$gid" "$data_path"
  elif [[ -n "$(find "$data_path" ! -user "$uid" -print -quit 2>/dev/null)" ]]; then
    warn "Einige Dateien gehören nicht UID $uid – bitte anpassen: sudo chown -R $uid:$gid \"$data_path\""
  fi
  if [[ "$essential" == "true" ]]; then
    warn "Diese Sicherung enthält keine OCR-PDFs und Vorschauen. Erzeugen Sie sie bei Bedarf über „Neu verarbeiten“ (Dokument bzw. Verarbeitung)."
  fi
  if [[ "$includes_sources" == "true" ]]; then
    info "Die Sicherung enthält Ihre Archivordner unter $backup/sources – diese werden nicht automatisch zurückkopiert."
    info "Bei Bedarf:  rsync -a \"$backup/sources/\" \"$(dms_abs_path "${DMS_SOURCES_DIR:-./sources}")/\""
  fi
fi

if (( start )); then
  step "LocalDMS starten"
  dms_compose up -d
  health=0
  "$DMS_ROOT/scripts/healthcheck.sh" --wait 600 --quiet || health=$?
  (( health < 2 )) || die "LocalDMS ist nach der Wiederherstellung nicht vollständig gestartet – docker compose logs web worker"
fi
ok "Wiederherstellung abgeschlossen."
