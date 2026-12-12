# LocalDMS – Implementierungsbericht

## Zusammenfassung

LocalDMS ist ein lokales Dokumentenmanagementsystem für Privathaushalte. Es importiert Dokumente aus vorhandenen
Ordnern oder Uploads, extrahiert Text und OCR, erstellt Suchindizes und kann lokal über Ollama klassifizieren,
Embeddings erzeugen und Fragen zu ausgewählten Dokumenten beantworten. Originalquellen bleiben read-only.

Die Lösung umfasst die vier .NET-Projekte Core, Infrastructure, Web und Worker, PostgreSQL 17 mit pgvector sowie
Docker Compose und Betriebswerkzeuge für Installation, Zustand, Sicherung, Restore und Update.

## Anforderungen und Referenz

Als Referenz wurde das lokale .NET-Werkzeug AnalyseDocs betrachtet. Dessen Muster für lokale Verarbeitung,
OCR-Unterstützung, überprüfbare KI-Vorschläge und Schutz der Originale flossen in die Anforderungen ein. LocalDMS
verwendet keine Laufzeitkomponenten aus diesem Projekt; es implementiert einen eigenständigen, persistenten
Archivworkflow. Details: [Analyse des Referenzprojekts](01-reference-project-analysis.md).

## Architektur

| Komponente | Aufgabe |
|---|---|
| `Dms.Core` | Domänenlogik, Parser, Normalisierung, Pfad- und KI-Validierung |
| `Dms.Infrastructure` | Datenbank, Dateiablage, Extraktion, OCR, Suche, Ollama, Jobs und Audit |
| `Dms.Web` | Razor Pages, HTTP-API, Authentifizierung, Verwaltung und Live-Updates |
| `Dms.Worker` | persistente Hintergrundverarbeitung mit I/O-, OCR- und KI-Lanes |
| PostgreSQL 17 + pgvector | Daten, Suchindex, Vektoren, Jobqueue und Ereignisse |
| Ollama | optionale lokale Modell-API für Klassifizierung, Embeddings und Assistent |

## Technologien und Versionen

- .NET SDK 10.0.404, Runtime 10.0.16; ASP.NET Core und EF Core 10.
- Npgsql EF Provider 10.0.4.
- PostgreSQL 17 mit `pgvector/pgvector:pg17`, Erweiterungen `vector`, `pg_trgm`, `unaccent`.
- Frontend: Tailwind CSS 4.3.5, Font Awesome 7.3.1 und PDF.js 6.5.438 lokal eingebunden; keine CDN-Abhängigkeiten.
- Textextraktion/OCR mit PdfPig, OCRmyPDF/Tesseract, OpenXML, LibreOffice und Mailparsern.
- Lokale Modelle werden über Ollama verwaltet. Die standardmäßige Modellwahl ist „Automatisch“ anhand der
  Präferenzlisten; `gemma4:e4b` und `bge-m3` sind Empfehlungen, keine fest gesetzten Defaults.

## Datenbank

Die Migrationen liegen in `src/Dms.Infrastructure/Data/Migrations`. Zentrale Bereiche sind Dokumente/Seiten/Quellen,
Metadaten und Kataloge, Jobs und Verarbeitungsevents, Kennungen, Suchlexikon, Chunks/Embeddings, Audit und Einstellungen.
Volltext nutzt PostgreSQL, Tippfehler- und Kennungssuche nutzen `pg_trgm`; semantische Suche verwendet modellbezogene
Vektoren und HNSW-Indizes. Vektoren werden mit parametrisiertem SQL verarbeitet, ohne feste Dimension im EF-Modell.

## Implementierte Funktionen

- Referenz- und verwaltete Quellen, Eingang, Upload, Duplikat- und Verschiebungserkennung, Offline-Schutz und Quarantäne.
- Seitenweise Extraktion, OCR, durchsuchbare abgeleitete PDF-Dateien und Vorschaubilder.
- Klassifizierung mit belegten Feldern, manuellen Korrektursperren und lernbaren Korrekturregeln.
- Volltext-, Metadaten-, Kennungs-, fehlertolerante und semantische Suche mit Filtern, Facetten, Trefferausschnitten
  und Sprung zur Fundstelle.
- RAG-Assistent mit Dokumentauswahl und Quellen; erkannte Summen-/Anzahlfragen können deterministisch aus der
  Datenbank berechnet werden.
- Verarbeitungsmonitor, SSE-Liveereignisse, Rollen, Audit, Steuerübersicht und CSV/XLSX/ZIP-Export.
- Installations-, Healthcheck-, Backup-, Restore-, Update- und Entwicklungsabläufe per Skript.

## Docker und Betrieb

Standardbetrieb erfolgt über Web, Worker und PostgreSQL. Quellordner sind im Container read-only; Anwendungscontainer
laufen mit eingeschränkten Rechten. Compose-Overrides unterstützen unter anderem Host-Ollama, eigenen Ollama-Container,
NVIDIA-GPU, SELinux und Entwicklung. Die Weboberfläche wird standardmäßig an Port 8080 veröffentlicht; PostgreSQL
bleibt im internen Compose-Netz.

## Tests und Qualität

| Prüfung | Ergebnis |
|---|---:|
| Build `dotnet build Dms.slnx -c Release` | 0 Warnungen, 0 Fehler |
| Unit-Tests | 128/128 bestanden |
| Integrationstests mit PostgreSQL/Testcontainers | 42/42 bestanden |
| `dotnet format … --verify-no-changes --severity warn` | sauber |
| npm audit | 0 bekannte Schwachstellen |
| Trivy Web-/Worker-Images | 0 HIGH/CRITICAL |

18 E2E-Szenarien wurden über Liveprüfungen, UI-/API-Checks und Integrationstests abgedeckt. Dazu gehören Setup,
Import/OCR/Suche, Metadatenkorrektur, Assistent, Pause/Fortsetzen, Ollama-Ausfall, Offline-Quelle,
Duplikaterkennung, Neustart sowie Backup/Restore/Disaster-Recovery. Einzelheiten und Messwerte stehen im
[Umsetzungsprotokoll](UMSETZUNGSPROTOKOLL.md).

## Leistung

Auf dem CPU-only-Testrechner (16 CPUs, 62 GiB RAM) dauerte OCR einer gescannten A4-Seite inklusive Indexierung
2,5–3,7 s. Klassifizierung benötigte je Dokument 32–94 s mit `llama3.2:3b` bzw. 71–149 s mit `gemma4:e4b`.
Embeddings lagen bei 0,1–3,1 s; Suche bei 66–160 ms; erste semantische Anfrage etwa 2,2 s. Die Werte sind
hardware- und modellabhängig.

## Sicherheit und Datenschutz

Anmeldung ist erforderlich; Rollen, Antiforgery, Login-Limit, Lockout, vertrauenswürdige Proxykonfiguration,
Pfadvalidierung, CSP und eingeschränkte Containerrechte sind implementiert. Dokumente und KI-Anfragen bleiben auf
lokal konfigurierten Speichern und Ollama; es gibt keine Laufzeittelemetrie. Modell- und Image-Downloads können
Internetverbindung benötigen. Die Lösung ist für das Heimnetz vorgesehen und nicht zur ungeschützten
Internetveröffentlichung bestimmt.

## Grenzen und offene Punkte

Wichtige Grenzen sind CPU-Laufzeit für KI, ungetestete GPU-Unterstützung, begrenzte Kandidaten je Suche,
modellabhängige semantische Schwellen, kein automatisches Wiederholen ausgeschöpfter KI-Fehler und mögliche
Vereinfachungen bei kleinen Assistentenmodellen. Die Liste weiterer Grenzen ist im
[Umsetzungsprotokoll](UMSETZUNGSPROTOKOLL.md) dokumentiert.

## Abweichungen und nächste Schritte

Die wesentlichen Korrekturen aus den E2E-Läufen waren präzisere Suchausschlüsse, OCR-tolerante IBAN-Erkennung,
Unterscheidung von Ollama-Ausfall und Modell-Timeout sowie die Behandlung nicht erreichbarer Quellen. Vorschläge für
spätere Erweiterungen sind bewusst nicht als bereits vorhandene Funktionen dargestellt:
[Erweiterungsmöglichkeiten](15-future-extensions.md).

## Start- und Nutzungsanleitung

Schrittweise Installation, Ersteinrichtung, Modellwahl, Dokumentimport, tägliche Befehle und Sicherung finden Sie in
der [Anleitung: LocalDMS starten und nutzen](ANLEITUNG-START-UND-NUTZUNG.md).
