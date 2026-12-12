#!/usr/bin/env bash
# LocalDMS – Sicherung im laufenden Betrieb.
# Datenbank als konsistenter Dump (pg_dump), Dateien per rsync. Unveränderte Dateien werden per Hardlink aus der
# vorherigen Sicherung übernommen: jede Sicherung ist vollständig, belegt aber nur Platz für neue Dateien.
set -euo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

usage() {
  cat <<'EOF'
Verwendung: ./scripts/backup.sh [Optionen]

Sichert LocalDMS im laufenden Betrieb nach DMS_BACKUP_DIR (Standard ./backups/localdms-JJJJMMTT-HHMMSS).

Gesichert werden: Datenbank (Metadaten, Korrekturen, Benutzer, Einstellungen, Suchindex), Originale, Eingang,
Quarantäne, verarbeiteter Eingang sowie OCR-PDFs, Office-/E-Mail-Vorschauen und Vorschaubilder.
Unveränderte Dateien werden per Hardlink aus der vorherigen Sicherung übernommen (belegt keinen zusätzlichen Platz).

Optionen:
  --target DIR      Zielordner (Standard: DMS_BACKUP_DIR aus .env bzw. ./backups)
  --keep N          Nur die neuesten N Sicherungen behalten, ältere löschen (Standard: DMS_BACKUP_KEEP; 0 = nie löschen)
  --essential       Nur Unersetzliches: Datenbank, Originale, Eingang, Quarantäne – ohne OCR-PDFs, Vorschauen und
                    verarbeiteten Eingang (dessen Inhalt liegt auch unter Originale). Kleiner, aber nach einer
                    Wiederherstellung müssen OCR und Vorschauen per „Neu verarbeiten“ erneut erzeugt werden.
  --with-sources    Zusätzlich die eingebundenen Archivordner (DMS_SOURCES_DIR) sichern
  --no-hardlinks    Jede Sicherung vollständig kopieren (z. B. für Ziele ohne Hardlink-Unterstützung)
  -h, --help        Diese Hilfe

Beispiel für Cron (täglich 2 Uhr, 14 Sicherungen behalten):
  0 2 * * * cd /pfad/zu/localDms && ./scripts/backup.sh --keep 14 >> backups/backup.log 2>&1
EOF
}

target="" keep="" essential=0 with_sources=0 hardlinks=1
while [[ $# -gt 0 ]]; do
  case "$1" in
    --target) target="${2:?--target erwartet einen Ordner}"; shift 2 ;;
    --keep) keep="${2:?--keep erwartet eine Zahl}"; shift 2 ;;
    --essential) essential=1; shift ;;
    --with-sources) with_sources=1; shift ;;
    --no-hardlinks) hardlinks=0; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; die "Unbekannte Option: $1" ;;
  esac
done

dms_require_docker
dms_load_env
keep="${keep:-${DMS_BACKUP_KEEP:-0}}"
[[ "$keep" =~ ^[0-9]+$ ]] || die "--keep erwartet eine Zahl (0 = nie löschen)."
data_path="$(dms_abs_path "${DMS_DATA_DIR:-./data}")"
sources_path="$(dms_abs_path "${DMS_SOURCES_DIR:-./sources}")"
backup_root="$(dms_abs_path "${target:-${DMS_BACKUP_DIR:-./backups}}")"
[[ -d "$data_path" ]] || die "Datenordner nicht gefunden: $data_path"
dms_service_running postgres || die "Der Datenbank-Container läuft nicht – LocalDMS zuerst starten (docker compose up -d)."

dms_lock

areas=(originals inbox quarantine)
(( essential )) || areas+=(processed derived thumbnails)

status_file="$data_path/backup-status.json"
started_at="$(date --iso-8601=seconds)"
start_epoch="$(date +%s)"
host="$(hostname 2>/dev/null || echo unbekannt)"
last_success=""
if [[ -r "$status_file" ]]; then
  last_success="$(sed -n 's/.*"lastSuccessAt"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$status_file" | head -n 1)"
  if [[ -z "$last_success" ]] && grep -q '"status"[[:space:]]*:[[:space:]]*"success"' "$status_file"; then
    last_success="$(sed -n 's/.*"finishedAt"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$status_file" | head -n 1)"
  fi
fi

json_value() { if [[ -n "$1" ]]; then printf '"%s"' "$(json_escape "$1")"; else printf 'null'; fi; }

# Schreibt backup-status.json (wird in der Weboberfläche unter Einstellungen → System & Wartung angezeigt).
write_status() {
  local status="$1" message="$2" size="${3:-}" finished="" duration="null"
  if [[ "$status" != "running" ]]; then
    finished="$(date --iso-8601=seconds)"
    duration=$(( $(date +%s) - start_epoch ))
  fi
  [[ "$status" == "success" ]] && last_success="$finished"
  local tmp="$status_file.tmp.$$"
  if ! {
    cat > "$tmp" <<EOF
{
  "status": "$status",
  "startedAt": "$started_at",
  "finishedAt": $(json_value "$finished"),
  "lastSuccessAt": $(json_value "$last_success"),
  "durationSeconds": $duration,
  "target": $(json_value "${final:-$backup_root}"),
  "sizeBytes": ${size:-null},
  "message": $(json_value "$message"),
  "host": $(json_value "$host"),
  "includesSources": $([[ $with_sources -eq 1 ]] && echo true || echo false),
  "essential": $([[ $essential -eq 1 ]] && echo true || echo false)
}
EOF
    mv -f "$tmp" "$status_file"
  } 2>/dev/null; then
    rm -f "$tmp" 2>/dev/null || true
    warn "Statusdatei $status_file konnte nicht geschrieben werden (Rechte?)."
  fi
}

phase="Vorbereitung"
work=""
final=""
on_exit() {
  local code=$?
  if (( code != 0 )); then
    [[ -n "$work" && -d "$work" ]] && rm -rf -- "$work"
    write_status failed "Sicherung fehlgeschlagen bei: $phase (Exit-Code $code). Details im Log der Sicherung."
    fail "Sicherung fehlgeschlagen bei: $phase"
  fi
}
trap on_exit EXIT

if [[ ! -d "$backup_root" ]]; then
  mkdir -p "$backup_root"
  chmod 700 "$backup_root" 2>/dev/null || true
fi
# Reste abgebrochener Läufe entfernen (unvollständig und damit wertlos).
find "$backup_root" -mindepth 1 -maxdepth 1 -type d -name 'localdms-*.partial' -exec rm -rf -- {} + 2>/dev/null || true

name="localdms-$(date +%Y%m%d-%H%M%S)"
work="$backup_root/$name.partial"
final="$backup_root/$name"
previous="$(dms_latest_backup "$backup_root")"
mkdir -p "$work/files"
chmod 700 "$work"
write_status running "Sicherung läuft …"

step "Sicherung nach $final"
if (( hardlinks )); then
  if ! command -v rsync >/dev/null 2>&1; then
    hardlinks=0
    warn "rsync ist nicht installiert – es wird vollständig kopiert (empfohlen: rsync installieren)."
  elif ! { : > "$work/.link-test" && ln "$work/.link-test" "$work/.link-test2"; } 2>/dev/null; then
    hardlinks=0
    info "Das Ziel unterstützt keine Hardlinks – es wird vollständig kopiert."
  fi
  rm -f "$work/.link-test" "$work/.link-test2"
fi

phase="Datenbank sichern"
db_started=$SECONDS
dms_compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc -Z 6' > "$work/database.dump"
dms_compose exec -T postgres pg_restore -l < "$work/database.dump" > /dev/null
db_bytes="$(stat -c %s "$work/database.dump")"
db_sha="$(sha256sum "$work/database.dump" | awk '{print $1}')"
(cd "$work" && sha256sum database.dump > SHA256SUMS)
pg_version="$(dms_psql "" -c "show server_version" 2>/dev/null | awk '{print $1}' || true)"
last_migration="$(dms_psql "" -c "select max(migration_id) from __ef_migrations_history" 2>/dev/null || true)"
document_count="$(dms_psql "" -c "select count(*) from documents" 2>/dev/null || echo 0)"
ok "Datenbank: $(human_size "$db_bytes"), $document_count Dokumente ($((SECONDS - db_started)) s)"

copy_tree() {
  local src="$1" dest="$2" link_dir="$3" rc=0
  mkdir -p "$dest"
  if command -v rsync >/dev/null 2>&1; then
    local opts=(-a --numeric-ids)
    [[ $hardlinks -eq 1 && -n "$link_dir" && -d "$link_dir" ]] && opts+=(--link-dest="$link_dir")
    rsync "${opts[@]}" "$src/" "$dest/" || rc=$?
    # 24 = Dateien sind während der Sicherung verschwunden (z. B. gerade verarbeiteter Eingang) – unkritisch.
    if (( rc == 24 )); then rc=0; fi
  else
    cp -a "$src/." "$dest/" || rc=$?
  fi
  return "$rc"
}

files_json=""
for area in "${areas[@]}"; do
  phase="Dateien sichern ($area)"
  src="$data_path/$area"
  [[ -d "$src" ]] || continue
  copy_tree "$src" "$work/files/$area" "${previous:+$previous/files/$area}"
  count="$(find "$work/files/$area" -type f | wc -l)"
  bytes="$(du -sb "$work/files/$area" | awk '{print $1}')"
  files_json+="${files_json:+,}
    \"$area\": { \"files\": $count, \"bytes\": $bytes }"
  ok "$area: $count Dateien, $(human_size "$bytes")"
done

if (( with_sources )); then
  phase="Archivordner sichern"
  if [[ -d "$sources_path" ]]; then
    copy_tree "$sources_path" "$work/sources" "${previous:+$previous/sources}"
    ok "Archivordner: $(human_size "$(du -sb "$work/sources" | awk '{print $1}')")"
  else
    warn "Archivordner nicht gefunden: $sources_path"
  fi
fi

phase="Konfiguration sichern"
if [[ -f "$DMS_ENV_FILE" ]]; then
  cp "$DMS_ENV_FILE" "$work/env.backup"
  chmod 600 "$work/env.backup"
fi

areas_json="$(printf '"%s",' "${areas[@]}")"
cat > "$work/manifest.json" <<EOF
{
  "format": 1,
  "application": "LocalDMS",
  "createdAt": "$started_at",
  "host": $(json_value "$host"),
  "essential": $([[ $essential -eq 1 ]] && echo true || echo false),
  "includesSources": $([[ $with_sources -eq 1 ]] && echo true || echo false),
  "areas": [${areas_json%,}],
  "database": {
    "file": "database.dump",
    "sha256": "$db_sha",
    "sizeBytes": $db_bytes,
    "postgresVersion": $(json_value "$pg_version"),
    "lastMigration": $(json_value "$last_migration"),
    "documents": ${document_count:-0}
  },
  "files": {$files_json
  }
}
EOF

phase="Abschluss"
mv "$work" "$final"
work=""
ln -sfn "$name" "$backup_root/latest" 2>/dev/null || true

total_bytes="$(du -sb "$final" | awk '{print $1}')"
new_bytes="$total_bytes"
if [[ -n "$previous" && -d "$previous" ]]; then
  new_bytes="$(du -sb "$previous" "$final" | awk 'END {print $1}')"
fi

if (( keep > 0 )); then
  phase="Alte Sicherungen aufräumen"
  mapfile -t existing < <(find "$backup_root" -mindepth 1 -maxdepth 1 -type d -name 'localdms-[0-9]*' ! -name '*.partial' -printf '%f\n' | sort -r)
  for old in "${existing[@]:keep}"; do
    [[ "$old" =~ ^localdms-[0-9]{8}-[0-9]{6}$ ]] || continue
    rm -rf -- "${backup_root:?}/$old"
    info "Alte Sicherung gelöscht: $old"
  done
fi

duration=$(( $(date +%s) - start_epoch ))
message="Datenbank ($document_count Dokumente) und ${#areas[@]} Dateibereiche gesichert$([[ $essential -eq 1 ]] && echo ' – nur Unersetzliches, ohne OCR-PDFs und Vorschauen'); neu belegt: $(human_size "$new_bytes")."
write_status success "$message" "$total_bytes"
trap - EXIT
ok "Sicherung abgeschlossen in ${duration}s: $final ($(human_size "$total_bytes"), davon neu belegt $(human_size "$new_bytes"))"
