# LocalDMS starten und nutzen

Diese Anleitung führt von der Installation bis zum täglichen Betrieb. LocalDMS speichert Dokumente lokal; das
optionale Ollama-Modell verarbeitet sie ebenfalls lokal. Für Wartung und Einstellungen benötigen Sie ein
Administratorkonto.

## 1. Voraussetzungen und Platz

Sie benötigen einen Linux-Rechner oder Server mit Docker Engine und Docker Compose v2. NAS-Ordner müssen bereits auf
dem Host eingehängt sein. Als grobe Größenordnung gelten ca. 1,7 GB für die Basis-Container-Images bzw. ca. 7 GB mit
eigenem Ollama-Container, zusätzlich der Speicher für Dokumente und Modelle.

Für KI empfehlen sich 16 GB RAM. `gemma4:e4b` benötigt im gemessenen Betrieb etwa 9,6 GB, `llama3.2:3b` etwa 3,1 GB
und `bge-m3` etwa 1,2 GB. Ein kleineres Sprachmodell kann auf einem Rechner mit 8 GB praktikabler sein. Ohne Ollama
funktionieren Import, Texterkennung und klassische Suche weiterhin.

## 2. Installieren und starten

Wechseln Sie in den LocalDMS-Projektordner und starten Sie den Installer:

```bash
./scripts/install.sh
```

Wichtige Optionen:

```bash
./scripts/install.sh --help
./scripts/install.sh --sources /mnt/nas/dokumente --data /srv/localdms
./scripts/install.sh --port 8080 --local-only
./scripts/install.sh --ollama host
```

Der Installer richtet `.env` ein und startet die Container. Bei `--local-only` ist die Oberfläche nur auf dem Rechner
selbst erreichbar. `--ollama auto` erkennt eine vorhandene lokale Ollama-Instanz; alternativ können Sie `host`,
`container`, `gpu` oder eine Ollama-URL wählen. Ändern Sie `POSTGRES_PASSWORD` in `.env` nicht nach Inbetriebnahme,
ohne die Konsequenzen für die bestehende Datenbank zu planen.

Warten Sie, bis die Weboberfläche gesund ist:

```bash
./scripts/healthcheck.sh --wait 120
docker compose ps
```

## 3. Ersteinrichtung und Einrichtungscode

Öffnen Sie die Adresse, die der Installer ausgibt. Vor der ersten Anmeldung ist ein einmaliger Einrichtungscode
erforderlich. Der Installer zeigt einen direkten Link mit Code an. Falls Sie ihn später benötigen, finden Sie ihn
unter `data/setup-token` oder in den Web-Logs:

```bash
docker compose logs web | grep Einrichtungscode
```

Öffnen Sie den angegebenen Link, legen Sie das Administratorkonto an und schließen Sie den Einrichtungsassistenten ab.
Der Code wird nach der Einrichtung ungültig. Geben Sie ihn nicht weiter.

## 4. Ollama und KI-Modelle einrichten (optional)

Öffnen Sie **Einstellungen → KI-Modelle** und prüfen Sie, ob Ollama verbunden ist. Modellzuweisungen stehen
standardmäßig auf **Automatisch**; LocalDMS verwendet das erste verfügbare Modell aus den Präferenzlisten. Als
praktische Wahl empfiehlt der Installer `gemma4:e4b` für Klassifizierung und Assistent und `bge-m3` für Embeddings.
Modelle werden erst nach Ihrer Bestätigung heruntergeladen.

Die Ollama-Adresse und das Anfrage-Zeitlimit finden Sie unter **Einstellungen → Allgemein → Ollama-Verbindung**.
Fehlt ein passendes Modell, zeigt LocalDMS „KI nicht erreichbar“ und versucht es später erneut. Ist Ollama nicht
erreichbar, warten KI-Jobs ohne Fehlversuche und werden nach Wiederherstellung der Verbindung fortgesetzt.

## 5. Dokumente hinzufügen

Sie können Dokumente auf drei Wegen bereitstellen:

1. **Archivordner:** Legen Sie Dateien in den bei der Einrichtung gewählten Quellordner. Referenzquellen werden
   read-only verarbeitet; LocalDMS verändert die Originale dort nicht. Zusätzliche Quellen richten Sie in
   **Einstellungen → Quellen** ein.
2. **Eingangsordner:** Kopieren Sie Dateien nach `data/inbox`. Je nach Einstellung werden sie nach der Verarbeitung
   behalten oder in den verarbeiteten Eingangsordner verschoben.
3. **Hochladen:** Verwenden Sie in der Weboberfläche die Schaltfläche **Hochladen**.

Duplikate werden anhand des Datei-Hashes erkannt. Neue Dokumente erscheinen in der Verarbeitung. Sobald Textextraktion
und Indexierung fertig sind, sind sie durchsuchbar; KI-Auswertung und Embeddings können danach noch laufen.

## 6. Suchen und Dokumente bearbeiten

Nutzen Sie das Suchfeld auf der Seite **Dokumente**. Der Modus **Intelligent** kombiniert Volltext, Metadaten,
Kennungen, fehlertolerante Suche und – sofern verfügbar – Bedeutungssuche. **Exakt** schaltet Fehlertoleranz und
Bedeutungssuche aus. **Nach Bedeutung** sucht semantisch; wenn das Anfrage-Embedding nicht verfügbar ist, fällt die
Suche mit Hinweis auf klassische Treffer zurück.

Beispiele:

```text
heizung wartung
IBAN DE02120300000000202051
Musterstadt -Strom
Rechnung -"Stadtwerke Musterstadt"
jahr:2024 typ:rechnung
```

Ein führendes Minus schließt ein Wort, eine Phrase oder eine Kennung aus. Ein Ausschluss entfernt genau die Treffer,
die der ausgeschlossene Begriff selbst exakt findet – nicht bloß ähnliche Teilwörter.

Auf der Dokumentdetailseite können Sie Metadaten prüfen oder korrigieren. Manuelle Korrekturen haben Vorrang vor
späteren KI-Läufen. Verwenden Sie **Fragen** auf der Detailseite oder **Assistent fragen** für ausgewählte Dokumente,
um den Assistenten auf eine begrenzte Dokumentauswahl einzugrenzen. Antworten können vereinfacht sein; prüfen Sie
wichtige Angaben immer anhand der separat angezeigten Quellen und Dokumente.

## 7. Verarbeitung, Meldungen und Rollen

Unter **Verarbeitung** sehen Sie wartende und laufende Jobs, Fehler, Worker-Status und Ereignisse. Werkzeugausgaben
werden im passenden Filter angezeigt. Ein Job mit „KI-Fehler“ nach ausgeschöpften Versuchen muss gegebenenfalls
manuell erneut ausgeführt werden. Bei „KI nicht erreichbar“ prüfen Sie dagegen zunächst Ollama und das Modell.

Vergeben Sie Rollen sparsam: Leser können Inhalte ansehen; Benutzer dürfen die vorgesehenen Dokumentaktionen
ausführen; Administratoren verwalten Benutzer, Quellen und Systemkonfiguration. Ein Leser erhält keinen Zugriff auf
administrative Protokolle.

## 8. Täglicher Betrieb

```bash
./scripts/healthcheck.sh --wait 30
docker compose ps
docker compose logs -f web worker
```

Stoppen und wieder starten:

```bash
docker compose stop
docker compose up -d
```

Aktualisieren Sie mit vorheriger Sicherung:

```bash
./scripts/update.sh
```

Mit `./scripts/update.sh --pull` wird zuvor ein Fast-Forward-Update aus Git versucht. Lesen Sie bei eigener
Konfiguration die Änderungshinweise, bevor Sie aktualisieren.

## 9. Sicherung und Wiederherstellung

Eine Sicherung erstellen:

```bash
./scripts/backup.sh --keep 14
```

Das Skript sichert Datenbank und verwaltete Dateien. Es enthält Quellordner nur mit `--with-sources`; sichern Sie
Quellarchive unabhängig davon nach Ihrer eigenen Aufbewahrungsstrategie. Beispiel für tägliche Sicherungen um 02:00
Uhr:

```cron
0 2 * * * cd /pfad/zu/localDms && ./scripts/backup.sh --keep 14 >> backups/backup.log 2>&1
```

Restore:

```bash
./scripts/restore.sh backups/latest
./scripts/healthcheck.sh --wait 120
```

Für einen neuen Host kopieren Sie zunächst das Repository und nötige Konfiguration, führen
`./scripts/install.sh --no-start` aus und spielen dann die Sicherung ein. Testen Sie Wiederherstellungen regelmäßig
auf einem getrennten Zielsystem. Details und Optionen: [Sicherung und Wiederherstellung](11-backup-and-restore.md).

## 10. Hilfe bei Problemen

Starten Sie mit `./scripts/healthcheck.sh` und den Logs (`docker compose logs web worker postgres`). Bei
Ollama-Problemen prüfen Sie Adresse und Modell unter **Einstellungen → Allgemein → Ollama-Verbindung** bzw.
**Einstellungen → KI-Modelle**. Weitere Fehlerbilder finden Sie in der [Fehlerbehebung](12-troubleshooting.md).
