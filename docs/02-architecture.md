# 2 Architektur

## Überblick

LocalDMS besteht aus einer Razor-Pages-Webanwendung, einem separaten Worker und PostgreSQL 17 mit pgvector. Beide
.NET-Prozesse greifen auf dieselbe Datenbank und denselben Datenordner zu. Ollama ist ein optionaler, lokal erreichbarer
Dienst für Klassifizierung, Assistent und Embeddings. Import, OCR und klassische Suche funktionieren auch ohne Ollama.

## Projekte und Abhängigkeiten

| Projekt | Verantwortung |
|---|---|
| `Dms.Core` | Domänenlogik ohne I/O: Parser, Suchsyntax, Jobregeln, Text- und Kennungsnormalisierung, Pfadprüfung und KI-Validierung |
| `Dms.Infrastructure` | PostgreSQL/EF Core, Dateiablage, Extraktion, OCR, Suche, Ollama-Clients, Jobs, Audit und Einstellungen |
| `Dms.Web` | Razor Pages, HTTP-API, Authentifizierung, Verwaltung und Server-Sent Events |
| `Dms.Worker` | Quellenscans, Import, OCR, Klassifizierung, Embeddings und Wartungsarbeiten |

`Dms.Infrastructure` hängt von `Dms.Core` ab; Web und Worker verwenden beide. Die Projekte und Tests sind in
[`Dms.slnx`](../Dms.slnx) zusammengefasst.

## Datenfluss

1. Quellen werden überwacht oder regelmäßig gescannt. Nicht erreichbare Quellwurzeln werden als offline markiert; ihre
   Dateien werden dabei nicht als fehlend behandelt.
2. Der Import berechnet SHA-256, erkennt Duplikate und Verschiebungen und legt bei verwalteter Ablage eine geschützte
   Archivkopie an.
3. Extraktion erzeugt seitenweisen Text, OCR-Ergebnisse und abgeleitete Vorschauen. Originale im Referenzmodus werden
   nicht verändert.
4. Die Indexierung speichert Volltext, Chunks, Kennungen und Suchlexikon. Ab diesem Zeitpunkt ist ein Dokument
   durchsuchbar.
5. Klassifizierung und Embedding laufen als getrennte KI-Jobs. KI-Felder ohne passenden Textbeleg werden verworfen;
   gesperrte manuelle Korrekturen bleiben erhalten.

## Hintergrundverarbeitung

Jobs liegen persistent in `processing_jobs`. Die Worker beanspruchen Jobs transaktional mit
`FOR UPDATE SKIP LOCKED`; Leases und Heartbeats ermöglichen Wiederaufnahme nach einem Prozessausfall. Lanes für
Ein-/Ausgabe, OCR und KI besitzen getrennte Parallelitätsgrenzen. PostgreSQL `LISTEN/NOTIFY` weckt Worker zeitnah,
Polling dient als Rückfallebene. Pipeline-Versionen verhindern, dass ein überholter Verarbeitungsschritt als aktuell
gilt.

Live-Status und Ereignisse werden über PostgreSQL gespeichert und per Server-Sent Events an die Weboberfläche
weitergegeben. Ein zusätzlicher Redis- oder SignalR-Dienst ist nicht erforderlich.

## Datenhaltung und Betriebsmodell

PostgreSQL speichert Metadaten, Benutzer, Jobs, Audit, Einstellungen und Suchstrukturen. Dateien liegen im eingebundenen
Datenverzeichnis; Quellordner werden getrennt und read-only eingebunden. Die Compose-Datei begrenzt den Zugriff der
Anwendungscontainer auf diese Mounts. Details: [Datenbankschema](07-database-schema.md),
[Docker-Betrieb](04-docker-deployment.md) und [Sicherung](11-backup-and-restore.md).
