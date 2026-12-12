# AGENTS.md – Hinweise für Entwickler und Coding Agents

Diese Datei beschreibt, wie LocalDMS aufgebaut ist, wie man es baut und testet und welche Regeln bei Änderungen gelten.
Nutzerdokumentation: [README.de.md](README.de.md), [README.md](README.md) und [docs/](docs/).

## Projektüberblick

LocalDMS ist ein lokal betriebenes Dokumentenmanagementsystem für Privathaushalte: .NET 10 (LTS), ASP.NET Core Razor
Pages + Minimal APIs, ein separater Worker-Prozess, PostgreSQL 17 mit pgvector, `pg_trgm` und `unaccent`, lokale KI
über Ollama. Oberfläche und Meldungen sind deutsch.

| Projekt | Aufgabe | Darf abhängen von |
|---|---|---|
| `src/Dms.Core` | Reine Fachlogik ohne I/O: Domänen-Enums, Textnormalisierung, Datums-/Betrags-/IBAN-Parser, Chunking, Suchsyntax-Parser, Pfadprüfung (`Security/PathGuard`), Job-Regeln, KI-Plausibilitätsprüfungen | – |
| `src/Dms.Infrastructure` | EF-Core-Modell und Migrationen, Dateiablage, Extraktion (PDF/Office/E-Mail/HTML), OCR (OCRmyPDF/Tesseract), LibreOffice, Ollama-Client, Klassifizierung, Embeddings, Suche, Assistent, Steuerexport, Job-Queue, Einstellungen, Audit | Core |
| `src/Dms.Web` | Razor Pages (`Pages/`), HTTP-API (`Api/DmsApi.cs`, `Api/AdminApi.cs`), Authentifizierung, Sicherheitsheader, Live-Ereignisse per Server-Sent Events, Frontend-Assets | Core, Infrastructure |
| `src/Dms.Worker` | Hintergrundverarbeitung: `JobDispatcher` (Lanes IO/OCR/KI), `ScanScheduler`, `SourceWatcherService`, `MaintenanceService`, `MetricsPublisher`, `NotificationListener` | Core, Infrastructure |
| `tests/Dms.UnitTests` | Schnelle Tests der Core-Logik und isolierter Infrastruktur | – |
| `tests/Dms.IntegrationTests` | Echte PostgreSQL-Datenbank (Testcontainers, `pgvector/pgvector:pg17`), Pipeline, Suche, Assistent, Web-API mit `WebApplicationFactory`; Ollama wird durch `StubOllama` ersetzt | – |

Datenfluss in Kurzform: Quelle scannen → `Import` (SHA-256, Duplikate, Verschiebungen, verwaltete Kopie) → `Extract`
(Text, OCR, Seiten, Kennungen, Volltextindex) → `Thumbnail` → `Classify` (Ollama, belegte Felder) → `Embed`
(Chunks + Vektoren). Jobs liegen persistent in `processing_jobs` (`Dms.Infrastructure/Jobs/JobQueue.cs`), werden per
`FOR UPDATE SKIP LOCKED` mit Lease geholt und über PostgreSQL `LISTEN/NOTIFY` angestoßen. Details:
[docs/02-architecture.md](docs/02-architecture.md).

## Befehle

Voraussetzung: .NET SDK 10 (siehe `global.json`, `rollForward: latestFeature`), Docker für Integrationstests und
Container. Paketversionen werden zentral in `Directory.Packages.props` gepflegt; Paketquelle ist nur nuget.org
(`nuget.config`).

```bash
dotnet build Dms.slnx -c Release                                         # Build (inkl. Frontend-Assets, falls sie fehlen)
dotnet test --project tests/Dms.UnitTests -c Release --no-build           # Unit-Tests
DMS_TEST_REQUIRE_DB=1 dotnet test --project tests/Dms.IntegrationTests -c Release --no-build   # Integrationstests (Docker nötig)
dotnet format Dms.slnx --verify-no-changes --severity warn                # Formatprüfung
dotnet list Dms.slnx package --vulnerable --include-transitive            # bekannte Schwachstellen in Paketen
```

- Ohne Docker werden die Integrationstests **übersprungen**, außer `DMS_TEST_REQUIRE_DB=1` ist gesetzt. Alternativ
  eine vorhandene Datenbank über `DMS_TEST_CONNECTION` (Benutzer mit CREATEDB-Recht, pgvector installiert).
- Testrunner ist Microsoft.Testing.Platform (xUnit v3) – daher `dotnet test --project …`.
- Frontend: `cd src/Dms.Web && npm ci && npm run build` (Tailwind CSS 4 + `copy-assets.cjs`, kopiert Font Awesome,
  pdf.js usw. nach `wwwroot/lib`). Keine CDNs – alle Assets werden lokal ausgeliefert. Fehlen die Assets, führt das
  MSBuild-Target `BuildFrontendAssets` das automatisch aus; im Docker-Build übernimmt das eine Node-Stufe
  (`SkipFrontendBuild=true`).
- Container bauen: `docker compose build` (Dockerfiles in `docker/`).

## Entwicklungsumgebung

```bash
./scripts/dev.sh          # Datenbank (Compose-Projekt localdms-dev, 127.0.0.1:54329) + Web (http://localhost:5080) + Worker
./scripts/dev.sh db       # nur die Datenbank, z. B. zum Debuggen aus der IDE
./scripts/dev.sh down     # Datenbank stoppen (Daten bleiben)
./scripts/dev.sh reset    # Datenbank und .dev/ löschen
```

Ports über `DMS_DEV_PORT` / `DMS_DEV_DB_PORT`. Laufzeitdaten liegen unter `.dev/` (ignoriert). Zugangsdaten der
Entwicklungsdatenbank `dms`/`dms` (nur an 127.0.0.1). Web und Worker nutzen `appsettings.Development.json`. Ollama
wird unter `http://localhost:11434` erwartet; ohne Ollama läuft alles außer den KI-Schritten.

## Datenbank und Migrationen

- EF Core 10 mit Npgsql, Namenskonvention snake_case. Modell: `src/Dms.Infrastructure/Data/DmsDbContext.cs` und
  `Entities.cs`; Migrationen unter `src/Dms.Infrastructure/Data/Migrations/`.
- Neue Migration:
  ```bash
  dotnet tool restore
  dotnet ef migrations add <Name> --project src/Dms.Infrastructure --startup-project src/Dms.Infrastructure
  ```
  `DesignTimeDbContextFactory` liest `ConnectionStrings__Dms` (Standard `localhost:5432`, `dms`/`dms`).
- Migrationen laufen beim Start der Web-Anwendung automatisch (`Database:AutoMigrate`, Standard `true`) bzw. mit
  `dotnet Dms.Web.dll --migrate-only`. Der Worker wartet, bis das Schema aktuell ist.
- Vektorspalten werden **nicht** über ein EF-Paket gemappt (das Pgvector-EF-Paket gab es zum Entwicklungszeitpunkt nur
  für EF 9), sondern als `vector` ohne feste Dimension mit Raw SQL gelesen und geschrieben. Ein HNSW-Index existiert je
  Embedding-Modell als Teilindex (`… WHERE model_id = n`), angelegt beim Aktivieren eines Modells.
- Raw SQL ausschließlich mit Parametern; Suchbegriffe laufen über den sicheren tsquery-Builder in `Dms.Core/Search`.

## Konventionen

- **Sprache:** Oberflächentexte, Logmeldungen für Anwender und Dokumentation auf Deutsch, Anrede „Sie“. Code-Bezeichner
  englisch, Kommentare deutsch und nur dort, wo sie etwas erklären.
- **C#:** `Nullable` und `ImplicitUsings` aktiv; primäre Konstruktoren, `sealed` als Standard für Klassen; asynchron mit
  `CancellationToken` durchreichen; `TimeProvider` statt `DateTime.Now` in testbarer Logik.
- **Originale sind unantastbar:** Unter `/sources` wird nie geschrieben (Mount ist zusätzlich read-only). Dateipfade aus
  Anfragen nur über `PathGuard`/`StorageOptions` auflösen (Containment-Prüfung, Symlinks werden abgewiesen). Verwaltete
  Dateien werden atomar geschrieben (temporäre Datei + Umbenennen).
- **Externe Programme** (ocrmypdf, tesseract, pdftoppm, soffice) nur über `ProcessRunner` mit `ArgumentList`
  (keine Shell), Zeitlimit und Beenden des Prozessbaums.
- **KI-Ausgaben sind unzuverlässig:** Jedes von Ollama gelieferte Feld wird gegen den Dokumenttext geprüft
  (`Dms.Core/Ai`); nicht belegte Werte werden verworfen. Manuelle Korrekturen haben immer Vorrang
  (gesperrte Felder in `Document.LockedFields`, Concurrency-Token). Dokumentinhalte gelten im Prompt als Daten, nicht
  als Anweisungen.
- **Prompts** liegen als Markdown in `src/Dms.Infrastructure/Prompts/*.md` (Embedded Resources). Die Prompt-Version
  ergibt sich aus einem Hash des Inhalts und wird mit jeder KI-Analyse gespeichert. Prompt-Änderungen mit mehreren
  Modellen gegentesten (mindestens ein 3B- und ein 7–9B-Modell).
- **Neue Einstellung:** Eigenschaft mit Standardwert in `Settings/DmsSettings.cs`, Formularfeld in
  `Pages/Settings/Index.cshtml`; gespeichert werden nur Abweichungen vom Standard (`settings.overrides`).
- **Neuer Verarbeitungsschritt / Änderung eines Schritts:** `JobType` und Lane-Zuordnung in
  `Dms.Core/Domain/Enums.cs`, Dedup-Schlüssel, Zeitlimit und Versuche in `Dms.Core/Jobs/JobRules.cs`, Handler
  (`IJobHandler`) in `Dms.Infrastructure/Processing`, Registrierung in `DependencyInjection.cs`. Ändert sich das
  Ergebnis eines bestehenden Schritts, `PipelineVersions` erhöhen: `StepTracker.IsCurrentAsync` behandelt Schritte mit
  älterer Version dann als veraltet, sodass eine erneute Verarbeitung sie wiederholt statt sie zu überspringen.
- **Live-Aktualisierung:** Ereignisse über `Notifier` (PostgreSQL NOTIFY, Nutzlast < 8000 Byte); das Web verteilt sie
  per SSE (`LiveEventHub`). Keine zusätzliche Infrastruktur (kein Redis, kein SignalR).
- **Sicherheit Web:** Standardmäßig ist jede Seite und jeder API-Endpunkt nur angemeldet erreichbar (Fallback-Policy);
  schreibende Endpunkte benötigen die Policy `Editors`, Verwaltung `Admins`. Zustandsändernde API-Aufrufe verlangen den
  Antiforgery-Header `RequestVerificationToken`. Keine Inline-Skripte (CSP), Ausgaben in JavaScript per `textContent`.
- **Abhängigkeiten:** Neue Pakete nur mit klarem Nutzen; Version in `Directory.Packages.props`; danach
  `dotnet list … --vulnerable` prüfen. Keine Telemetrie, keine externen Dienste zur Laufzeit (außer dem konfigurierten
  Ollama).

## Tests

- Neue Fachlogik in `Dms.Core` → Unit-Test in `tests/Dms.UnitTests` (thematisch passende Datei).
- Datenbank-, Pipeline-, Such- oder API-Verhalten → Integrationstest; Beispieldokumente erzeugt
  `Infrastructure/SampleDocuments.cs`, KI-Antworten liefert `StubOllama` deterministisch.
- Vor jedem Abschluss: Build, beide Testprojekte, Formatprüfung.

## Verbote

- Keine Änderungen außerhalb dieses Repositorys; keine Systempakete installieren.
- Bestehende fremde Container, Images und Volumes nicht verändern; eine vorhandene Ollama-Installation nicht
  umkonfigurieren und keine Modelle ohne Zustimmung des Nutzers laden.
- Keine Dateien in eingebundenen Quellordnern verändern, verschieben oder löschen.
- Keine Geheimnisse committen (`.env` ist ignoriert; `.env.example` enthält nur Platzhalter).
- Keine CDN-Abhängigkeiten, kein Nachladen von Skripten oder Schriften aus dem Internet.
