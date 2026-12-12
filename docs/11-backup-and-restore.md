# 11 Sicherung und Wiederherstellung

## Sicherung erstellen

Die Sicherung kann im laufenden Betrieb erstellt werden:

```bash
./scripts/backup.sh
```

Standardziel ist `./backups`. Gesichert werden die PostgreSQL-Datenbank und die verwalteten Dateien einschließlich
Originale, Eingang, Quarantäne und abgeleitete Vorschauen/OCR-Dateien. Der Dump wird mit `pg_dump` erzeugt und mit
SHA-256-Prüfsumme im Sicherungsmanifest dokumentiert. Unveränderte Dateien können per Hardlink aus der vorherigen
Sicherung übernommen werden; das spart Speicherplatz, setzt aber ein Dateisystem mit Hardlink-Unterstützung voraus.

Wichtige Optionen:

```bash
./scripts/backup.sh --help
./scripts/backup.sh --target /srv/backups/localdms --keep 14
./scripts/backup.sh --essential
./scripts/backup.sh --with-sources
./scripts/backup.sh --no-hardlinks
```

`--essential` lässt wiederherstellbare Ableitungen aus; nach dem Restore müssen betroffene Dokumente erneut verarbeitet
werden. Quellordner sind standardmäßig nicht enthalten. Die `.env` wird mit eingeschränkten Dateirechten in der
Sicherung abgelegt und enthält vertrauliche Zugangsdaten: schützen Sie den Sicherungsort.

Für tägliche Sicherungen um 02:00 Uhr und 14 Aufbewahrungen kann ein Cron-Eintrag verwendet werden:

```cron
0 2 * * * cd /pfad/zu/localDms && ./scripts/backup.sh --keep 14 >> backups/backup.log 2>&1
```

## Wiederherstellen

```bash
./scripts/restore.sh backups/latest
```

Das Skript stoppt Web und Worker, erstellt vorsorglich einen `pre-restore`-Datenbankdump, ersetzt die Datenbank,
kopiert Dateien zurück und startet die Anwendung wieder. Vorhandene Dateien bleiben erhalten. Für einen neuen Host
kopieren Sie zuerst Repository und Konfiguration, führen `./scripts/install.sh --no-start` aus und stellen danach die
Sicherung wieder her.

Optionen wie `--skip-db`, `--skip-files`, `--no-start` und `--yes` sind mit `./scripts/restore.sh --help` dokumentiert.
Führen Sie `./scripts/healthcheck.sh --wait 120` nach der Wiederherstellung aus und prüfen Sie Anmeldung, Dokumente
und Verarbeitung.

## Empfehlung

Bewahren Sie mindestens eine Sicherung getrennt vom Server auf. Eine erfolgreiche Erstellung allein beweist nicht, dass
eine Wiederherstellung gelingt: testen Sie den Restore regelmäßig auf einem separaten Zielsystem und schützen Sie
Sicherungen vor unbefugtem Zugriff.
