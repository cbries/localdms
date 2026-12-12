# LocalDMS

[![Lizenz: MIT](https://img.shields.io/badge/Lizenz-MIT-yellow.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![Docker](https://img.shields.io/badge/Docker-Compose-2496ED.svg)](https://docs.docker.com/compose/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-17-336791.svg)](https://www.postgresql.org/)

[English](README.md) | **Deutsch**

Projektseite: [localdms.dev](https://localdms.dev)

Lokales, KI-gestütztes Dokumentenmanagement für den Privathaushalt. LocalDMS liest vorhandene Dokumentenordner (auch vom
NAS) **nur lesend** ein, erkennt Text per OCR, klassifiziert Dokumente mit einem Ollama-Endpunkt, macht alles per
Volltext-, Tippfehler- und Bedeutungssuche auffindbar und beantwortet Fragen zu Ihren Unterlagen mit Quellenangaben.
Eine Cloud ist nicht erforderlich; Dokumentinhalte werden an den konfigurierten Ollama-Endpunkt gesendet. Betreiben
Sie diesen lokal, bleiben die KI-Anfragen auf Ihrem Rechner bzw. in Ihrem Netz.

![Verarbeitungs- und Monitoring-Dashboard von LocalDMS](docs/images/localdms-dashboard.png)

Das Dashboard zeigt laufende Verarbeitung, persistente Warteschlangen, Worker-Überwachung sowie OCR- und
KI-Komponenten.

- **Import:** eingebundene Archivordner (Referenzmodus, Originale bleiben unverändert am Ort), Eingangsordner und
  Upload per Drag & Drop; Duplikaterkennung per SHA-256; Verschiebungen und Umbenennungen werden erkannt.
- **Texterkennung:** PDF-Text, OCR für Scans und Fotos (OCRmyPDF/Tesseract, Deutsch + Englisch), Office-, OpenDocument-,
  E-Mail-, Text- und HTML-Dateien; durchsuchbare OCR-PDFs werden getrennt vom Original gespeichert.
- **Suche:** Volltext mit deutscher Wortstammbildung, Tippfehlertoleranz, Kennungen (IBAN, Rechnungsnummern …),
  semantische Suche („Wände streichen lassen“ findet die Malerrechnung), Facetten und direkter Sprung zur Fundstelle
  im PDF.
- **Lokale KI:** Titel, Dokumenttyp, Kategorie, Korrespondent, Datum, Beträge, Steuerrelevanz – mit Belegstelle im
  Text; manuelle Korrekturen haben Vorrang und werden als Regeln gelernt.
- **Dokumentenassistent:** Fragen in natürlicher Sprache, Antworten mit Quellenverweisen; Summenfragen werden
  exakt aus der Datenbank berechnet.
- **Steuern & Berichte:** Jahresübersicht steuerrelevanter Belege, Export als CSV, Excel oder ZIP.
- **Betrieb:** persistente, wiederaufnehmbare Verarbeitung, Live-Monitoring (Warteschlange, Worker, Live-Protokoll),
  Rollen (Administrator/Benutzer/Leser), Skripte für Installation, Zustandsprüfung, Sicherung, Wiederherstellung und
  Update.
- **Ohne KI nutzbar:** Import, OCR und klassische Suche funktionieren auch ohne Ollama; KI-Schritte werden
  nachgeholt, sobald ein Modell verfügbar ist.

## Projektstatus

**Frühe Entwicklung / experimentell.** Import, Extraktion, OCR, Suche, persistente Verarbeitungsschlangen und
Webadministration sind implementiert. Eine belastbare Zusage zur Produktionsreife besteht noch nicht. KI-Ergebnisse
können unvollständig oder falsch sein und müssen von Menschen geprüft werden. Es werden keine öffentlichen
Performance-Benchmarks oder eine Zertifizierung zur Produktionsreife behauptet.

## Mit KI entwickelt

LocalDMS ist auch ein Experiment moderner KI-gestützter Softwareentwicklung.

Nach Einschätzung des ursprünglichen Autors wurden ungefähr 99 % der Implementierung mit GitHub Copilot und
KI-Coding-Agents unter Verwendung von **Fusion** erzeugt. Dies ist eine persönliche Schätzung, keine automatisierte
Analyse der Urheberschaft und kein Maß für Softwarequalität, Korrektheit oder Testabdeckung.

Das Projekt wurde von einem menschlichen Softwareentwickler konzipiert, gesteuert und fachlich bewertet. Die
Verantwortung umfasste Anforderungen, Architekturentscheidungen, Technologiewahl, Integration und Gesamtleitung.
KI-generierter Code kann Defekte, Sicherheitsprobleme und falsche Annahmen enthalten. Unabhängige Prüfung, Tests und
Beiträge der Community werden ausdrücklich unterstützt.

Siehe [AI_DISCLOSURE.md](AI_DISCLOSURE.md). Diese Offenlegung betrifft die Entwicklung; sie ist von der optionalen
Ollama-Laufzeitumgebung zur Dokumentklassifizierung und Einbettungserzeugung zu unterscheiden.

## Quick Start

**Voraussetzungen:** Linux-Rechner (oder NAS/Server) mit Docker Engine und Docker Compose ≥ 2.24. Speicherplatz:
ca. 1,7 GB für die Images (mit eigenem Ollama-Container ca. 7 GB) plus Platz für die KI-Modelle (`gemma4:e4b` 9,6 GB,
`bge-m3` 1,2 GB) und Ihre Dokumente. Arbeitsspeicher: 16 GB empfohlen – `gemma4:e4b` belegt geladen ca. 9,6 GB,
`bge-m3` 1,2 GB; mit dem kleineren `llama3.2:3b` (3,1 GB) genügen 8 GB. Ollama ist optional – ist keines vorhanden,
startet LocalDMS einen eigenen Ollama-Container.

```bash
cd localdms                       # Repository-Ordner
./scripts/install.sh              # erzeugt .env, erkennt Ollama/SELinux, baut und startet alles (erstes Mal: einige Minuten)
```

1. Das Skript zeigt am Ende die Adresse an, z. B. `http://192.168.1.20:8080`. Dort öffnet sich beim ersten Aufruf der
   **Einrichtungsassistent**: Administratorkonto anlegen, Archivordner auswählen, KI aktivieren.
2. Ihre Dokumente: Archivordner nach `./sources` legen bzw. dort einbinden (oder bei der Installation
   `--sources /mnt/nas/dokumente` angeben) – oder Dateien einfach in den Eingangsordner `./data/inbox` kopieren
   bzw. in der Oberfläche über **Hochladen** hinzufügen.
3. KI-Modelle unter **Einstellungen → KI-Modelle** wählen bzw. laden (Empfehlung: `gemma4:e4b` für die Analyse,
   `bge-m3` für die semantische Suche). Ein Download startet nur nach Ihrer Bestätigung.

Wichtige Optionen von `install.sh`: `--sources DIR` (Archivordner), `--data DIR` (Datenordner), `--port N`,
`--local-only` (nur von diesem Rechner erreichbar), `--ollama auto|host|container|gpu|URL`. Alle Optionen:
`./scripts/install.sh --help`.

**Ohne Skript** (gleiches Ergebnis, manuell):

```bash
cp .env.example .env              # danach POSTGRES_PASSWORD in .env auf ein langes Zufallspasswort setzen
mkdir -p data sources
docker compose up -d --build
```

Die ausführliche Schritt-für-Schritt-Anleitung steht in
[docs/ANLEITUNG-START-UND-NUTZUNG.md](docs/ANLEITUNG-START-UND-NUTZUNG.md).

## Tägliche Befehle

| Aufgabe | Befehl |
|---|---|
| Zustand prüfen (mit Hinweisen zur Behebung) | `./scripts/healthcheck.sh` |
| Status der Container | `docker compose ps` |
| Logs ansehen | `docker compose logs -f web worker` |
| Sicherung erstellen | `./scripts/backup.sh` (Cron-Beispiel: `./scripts/backup.sh --help`) |
| Sicherung wiederherstellen | `./scripts/restore.sh backups/latest` |
| Aktualisieren (mit vorheriger Sicherung) | `./scripts/update.sh` bzw. `./scripts/update.sh --pull` |
| Stoppen / Starten | `docker compose stop` / `docker compose up -d` |

## Dokumentation

| Thema | Datei |
|---|---|
| Start- und Nutzungsanleitung | [docs/ANLEITUNG-START-UND-NUTZUNG.md](docs/ANLEITUNG-START-UND-NUTZUNG.md) |
| Benutzerhandbuch | [docs/14-user-guide.md](docs/14-user-guide.md) |
| Installation und Voraussetzungen | [docs/03-installation.md](docs/03-installation.md) |
| Docker-Betrieb, Ollama-Varianten, GPU, NAS, SELinux | [docs/04-docker-deployment.md](docs/04-docker-deployment.md) |
| Konfiguration (`.env`, Einstellungen) | [docs/05-configuration.md](docs/05-configuration.md) |
| Dokumentenverarbeitung und OCR | [docs/06-document-processing.md](docs/06-document-processing.md) |
| Datenbankschema und Migrationen | [docs/07-database-schema.md](docs/07-database-schema.md) |
| Suche | [docs/08-search-architecture.md](docs/08-search-architecture.md) |
| Lokale KI und Ollama | [docs/09-local-ai-and-ollama.md](docs/09-local-ai-and-ollama.md) |
| Sicherheit | [docs/10-security.md](docs/10-security.md) |
| Sicherung und Wiederherstellung | [docs/11-backup-and-restore.md](docs/11-backup-and-restore.md) |
| Fehlerbehebung | [docs/12-troubleshooting.md](docs/12-troubleshooting.md) |
| Leistung | [docs/13-performance.md](docs/13-performance.md) |
| Erweiterungsmöglichkeiten | [docs/15-future-extensions.md](docs/15-future-extensions.md) |
| Architektur | [docs/02-architecture.md](docs/02-architecture.md) |
| Analyse des Referenzprojekts | [docs/01-reference-project-analysis.md](docs/01-reference-project-analysis.md) |
| Ergebnisbericht | [docs/IMPLEMENTATION-REPORT.md](docs/IMPLEMENTATION-REPORT.md) |
| Umsetzungsprotokoll (Annahmen, Entscheidungen) | [docs/UMSETZUNGSPROTOKOLL.md](docs/UMSETZUNGSPROTOKOLL.md) |
| Hinweise für Entwickler und Coding Agents | [AGENTS.md](AGENTS.md) |
| Beiträge | [CONTRIBUTING.md](CONTRIBUTING.md) |
| Sicherheitsmeldungen | [SECURITY.md](SECURITY.md) |

## Aufbau

```
localdms/
├── src/Dms.Core            Reine Fachlogik (Textnormalisierung, Parser, Chunking, Suchsyntax, Pfadprüfung …)
├── src/Dms.Infrastructure  Datenbank (EF Core, Migrationen), Extraktion, OCR, Ollama, Jobs, Suche, Exporte
├── src/Dms.Web             Weboberfläche (Razor Pages) und HTTP-API
├── src/Dms.Worker          Hintergrundverarbeitung (Scan, Import, OCR, KI, Embeddings, Metriken)
├── tests/                  Unit- und Integrationstests (PostgreSQL per Testcontainers)
├── docker/                 Dockerfiles für Web und Worker
├── docker-compose*.yml     Standardbetrieb und Varianten (Host-Netzwerk, Ollama-Container, GPU, SELinux, Entwicklung)
├── scripts/                install, healthcheck, backup, restore, update, dev
├── data/                   Ihre Daten (Originale, OCR-PDFs, Vorschauen, Eingang) – nicht im Git
└── sources/                Standard-Archivordner (nur lesend eingebunden) – nicht im Git
```

## Sicherheitshinweis

LocalDMS ist für das Heimnetz gedacht. Geben Sie den Port nicht ins Internet frei. Für Zugriff von unterwegs nutzen
Sie ein VPN (z. B. WireGuard); für HTTPS im Heimnetz einen Reverse Proxy – Details in
[docs/10-security.md](docs/10-security.md).

## Entwicklung

.NET SDK 10 und Docker genügen: `./scripts/dev.sh` startet eine Entwicklungsdatenbank im Container sowie Web und
Worker lokal. Build-, Test- und Konventionshinweise stehen in [AGENTS.md](AGENTS.md). GitHub Actions ist so
konfiguriert, dass der Workflow Build, Formatprüfung sowie Unit- und Integrationstests ausführt.

Die ausführliche technische und Nutzer-Dokumentation ist derzeit überwiegend auf Deutsch. Änderungen und
Sicherheitsmeldungen: [CONTRIBUTING.md](CONTRIBUTING.md) und [SECURITY.md](SECURITY.md).

## Lizenz

LocalDMS steht unter der MIT-Lizenz. Siehe [LICENSE](LICENSE).
