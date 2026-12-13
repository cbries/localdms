# 5 Konfiguration

HomeDMS wird auf drei Ebenen konfiguriert. Für den Alltag genügt die Weboberfläche; die `.env` braucht man nur für
Start-Parameter wie Ports, Ordner und Ressourcen.

| Ebene | Wo | Wofür | Wirksam |
|---|---|---|---|
| 1 `.env` | Datei im HomeDMS-Ordner (Vorlage [`.env.example`](../.env.example), erzeugt von `scripts/install.sh`) | Container-Start: Compose-Varianten, Ports, Ordner, Datenbankpasswort, Ressourcenlimits | nach `docker compose up -d` |
| 2 Umgebungsvariablen / `appsettings.json` | `environment:` in den Compose-Dateien oder `src/Dms.*/appsettings.json` | Verbindungszeichenfolge, Pfade, Protokollierung, **Standardwerte** aller Einstellungen | nach Neustart von Web/Worker |
| 3 Weboberfläche | **Einstellungen** (Administratoren) | KI, Modelle, OCR, Verarbeitung, Suche, Aufbewahrung, Quellen, Benutzer | sofort (spätestens nach 5 Sekunden in Web und Worker) |

**Vorrang:** Weboberfläche > Umgebungsvariable > `appsettings.json` > eingebauter Standard. In der Datenbank werden nur
die **Abweichungen** vom Standard gespeichert (Tabelle `application_settings`, Schlüssel `settings.overrides`). Ändern
Sie also später einen Standard per Umgebungsvariable, wirkt er für alle Werte, die nicht in der Oberfläche
überschrieben wurden. Jede Einstellung zeigt in der Oberfläche ihren Standardwert an; geänderte Werte sind mit
„geändert“ markiert.

## 5.1 Die Datei `.env`

`.env` enthält das Datenbankpasswort und hat deshalb die Rechte `600` (setzt `install.sh`). Kommentare nur in eigenen
Zeilen, Werte ohne Anführungszeichen.

| Variable | Standard | Bedeutung |
|---|---|---|
| `COMPOSE_FILE` | `docker-compose.yml` | Betriebsvariante als Liste von Compose-Dateien, getrennt durch `:` (siehe [4 Docker-Betrieb](04-docker-deployment.md)) |
| `POSTGRES_PASSWORD` | – (Pflicht) | Datenbankpasswort. Wird **nur beim allerersten Start** übernommen; spätere Änderungen hier ändern das Passwort in der Datenbank nicht |
| `POSTGRES_USER`, `POSTGRES_DB` | `dms`, `dms` | Datenbankbenutzer und -name |
| `DMS_UID`, `DMS_GID` | `1000` | Benutzer-/Gruppen-ID, unter der Web und Worker laufen; ihr muss der Datenordner gehören |
| `DMS_DATA_DIR` | `./data` | Datenordner (Originale, OCR-PDFs, Vorschauen, Eingang, Exporte, Quarantäne). Muss existieren |
| `DMS_SOURCES_DIR` | `./sources` | Ihr Archiv, z. B. ein NAS-Mount. Wird **nur lesend** als `/sources` eingebunden. Muss existieren |
| `DMS_POSTGRES_DATA_DIR` | `/var/lib/localdms/postgres` | Nur mit `docker-compose.storage.yml`: Host-Verzeichnis für PostgreSQL; muss existieren und für den PostgreSQL-Prozess beschreibbar sein |
| `DMS_HTTP_PORT` | `8080` | Port der Weboberfläche |
| `DMS_BIND_ADDRESS` | `0.0.0.0` | `0.0.0.0` = im Heimnetz erreichbar, `127.0.0.1` = nur auf diesem Rechner (z. B. hinter Reverse Proxy) |
| `DMS_TRUST_FORWARDED_HEADERS` | `false` | Nur hinter eigenem Reverse Proxy auf `true`: wertet `X-Forwarded-For/-Proto` aus |
| `DMS_TRUSTED_PROXIES` | leer | Vertrauenswürdige Proxy-IP-Adressen, kommasepariert; nur zusammen mit `DMS_TRUST_FORWARDED_HEADERS=true` |
| `DMS_DB_HOST_PORT` | `54329` | Nur Host-Netzwerk- und Entwicklungsvariante: PostgreSQL-Port auf `127.0.0.1` |
| `OLLAMA_BASE_URL` | leer | Adresse von Ollama aus Sicht der Container. Leer = Standard der Variante: Bridge `http://host.docker.internal:11434`, Host-Netzwerk `http://127.0.0.1:11434`, Ollama-Container `http://ollama:11434` (die Container-Variante setzt die Adresse fest) |
| `TZ` | `Europe/Berlin` | Zeitzone aller Container |
| `DMS_WEB_MEMORY` | `1g` | Speicherlimit Web |
| `DMS_WORKER_MEMORY` | `4g` | Speicherlimit Worker (OCR und LibreOffice brauchen Speicher) |
| `DMS_WORKER_CPUS` | `0` | CPU-Kerne für den Worker, `0` = unbegrenzt |
| `DMS_POSTGRES_MEMORY` | `2g` | Speicherlimit PostgreSQL |
| `DMS_PG_SHARED_BUFFERS`, `DMS_PG_MAINTENANCE_WORK_MEM` | `256MB` | PostgreSQL-Speicherparameter |
| `DMS_INSTALL_LIBREOFFICE` | `true` | LibreOffice ins Worker-Image (alte Office-Formate, Office-Vorschau; ca. +450 MB). Änderung erfordert `docker compose build worker` |
| `DMS_OLLAMA_IMAGE` | `ollama/ollama:latest` | Nur Ollama-Container: Image/Version |
| `DMS_BACKUP_DIR` | `./backups` | Ziel von `scripts/backup.sh` |
| `DMS_BACKUP_KEEP` | `0` | Anzahl aufzubewahrender Sicherungen, `0` = nie automatisch löschen |

Weitere, seltener benötigte Variablen, die die Compose-Dateien auswerten (Standardwert in Klammern):
`DMS_POSTGRES_IMAGE` (`pgvector/pgvector:pg17`), `DMS_WEB_IMAGE` / `DMS_WORKER_IMAGE` (`localdms-web:latest` /
`localdms-worker:latest`), `DMS_WORKER_NAME` (`worker`), `DMS_SOURCE_REVISION` (Git-Revision fürs Image, setzen
`install.sh`/`update.sh`), für den Ollama-Container `OLLAMA_NUM_PARALLEL` (`1`) und
`OLLAMA_MAX_LOADED_MODELS` (`2`). Die Modellhaltezeit wird pro Anfrage über **Einstellungen → Allgemein →
Ollama-Verbindung → Modell im Speicher halten** gesetzt, nicht über `OLLAMA_KEEP_ALIVE`.

Nach einer Änderung an `.env`:

```bash
docker compose up -d            # übernimmt geänderte Variablen (Container werden bei Bedarf neu erstellt)
./scripts/healthcheck.sh
```

`./scripts/install.sh --force` erzeugt die `.env` neu (die bisherige wird als `.env.bak-<Zeitstempel>` gesichert,
das Datenbankpasswort bleibt erhalten).

## 5.2 Umgebungsvariablen und `appsettings.json`

Alle Werte aus `appsettings.json` lassen sich per Umgebungsvariable setzen; der Doppelpunkt der Hierarchie wird zu
`__` (zwei Unterstriche), z. B. `Search:SemanticMinSimilarity` → `Search__SemanticMinSimilarity`. Eigene Variablen
ergänzen Sie am besten in einer zusätzlichen Compose-Datei (z. B. `docker-compose.local.yml` mit
`services: worker: environment: …`), die Sie an `COMPOSE_FILE` anhängen – so bleiben die mitgelieferten Dateien
updatefest.

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `ConnectionStrings:Dms` | aus `.env` zusammengesetzt | Npgsql-Verbindungszeichenfolge |
| `Storage:DataRoot` | `/data` | Wurzel aller verwalteten Ordner |
| `Storage:SourcesPath`, `InboxPath`, `OriginalsPath`, `ProcessedPath`, `ThumbnailsPath`, `DerivedPath`, `ExportsPath`, `QuarantinePath`, `TempPath` | `<DataRoot>/sources`, `/inbox`, `/originals`, `/processed`, `/thumbnails`, `/derived`, `/exports`, `/quarantine`, `/temp` | Einzelne Ordner abweichend festlegen (in Docker setzt Compose `Storage__SourcesPath=/sources`) |
| `Storage:AllowedSourceRoots` | leer = Quellen- und Eingangsordner | Ordner, unterhalb derer Administratoren Quellen anlegen dürfen (Liste: `Storage__AllowedSourceRoots__0=…`) |
| `Database:AutoMigrate` | `true` | Web-Anwendung führt Datenbankmigrationen beim Start aus |
| `Web:TrustForwardedHeaders` | `false` | Weitergeleitete Header eines Reverse Proxys auswerten (aus `DMS_TRUST_FORWARDED_HEADERS`) |
| `Web:TrustedProxies` | leer | Explizite vertrauenswürdige Proxy-Adressen; Forwarded-Header nicht pauschal aus dem Heimnetz akzeptieren |
| `Worker:Name` | Rechnername | Stabiler Worker-Name; ein neu gestarteter Worker übernimmt sofort die unterbrochenen Jobs seines Vorgängers (Compose: `worker`) |
| `Worker:HeartbeatFile` | `/tmp/dms-worker-heartbeat` | Datei, die der Container-Healthcheck des Workers prüft |
| `Logging:LogLevel:*` | `Information`, Microsoft-Komponenten `Warning` | Protokollierungsgrad, z. B. `Logging__LogLevel__Default=Debug` |

## 5.3 Einstellungen in der Weboberfläche

**Einstellungen → Allgemein** gliedert sich in die Abschnitte KI, Ollama, OCR, Verarbeitung, Suche und Aufbewahrung.
Der Schlüssel in der Tabelle ist zugleich der Name der Umgebungsvariablen für einen abweichenden Standardwert
(z. B. `Ocr__Languages=deu+eng+fra`).

### KI (`Ai`)

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `Ai:Enabled` | `true` | Hauptschalter für Klassifizierung, Extraktion, Embeddings und Assistent |
| `Ai:AutoClassify` | `true` | Neue Dokumente automatisch analysieren |
| `Ai:AutoEmbed` | `true` | Neue Dokumente automatisch für die semantische Suche aufbereiten |
| `Ai:ReviewThreshold` | `0.6` (Oberfläche: 60 %) | Unterhalb dieser Konfidenz werden neue KI-Vorschläge nicht übernommen und das Dokument wird zur Prüfung markiert |
| `Ai:MaxInputChars` | `30000` | Maximale Textmenge je Analyse |
| `Ai:UseImagesForPoorText` | `true` | Bei schwacher OCR Seitenbilder an ein multimodales Modell mitsenden |
| `Ai:VisionTranscription` | `false` | Schwach erkannte Seiten zusätzlich vom Bildmodell abschreiben lassen (rechenintensiv) |
| `Ai:MaxVisionPages` | `3` | Höchstzahl Seitenbilder je Dokument (1–8) |
| `Ai:AssistantMaxSources` | `8` | Höchstzahl Quellen je Assistentenantwort (2–20) |

### Ollama (`Ollama`)

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `Ollama:BaseUrl` | `http://host.docker.internal:11434` (Compose setzt den Wert je Variante) | Adresse der Ollama-API; Oberfläche: **Einstellungen → Allgemein → Ollama-Verbindung** |
| `Ollama:KeepAlive` | `5m` | Wie lange Ollama ein Modell nach der letzten Anfrage im Speicher hält (`0` = sofort entladen); wird pro Anfrage übergeben |
| `Ollama:MaxConcurrentRequests` | `1` | Gleichzeitige Anfragen an Ollama |
| `Ollama:RequestTimeoutSeconds` | `300` | Zeitlimit je Anfrage |
| `Ollama:ContextWindow` | `8192` | Untergrenze für das Kontextfenster (`num_ctx`); der tatsächliche Wert wird je Anfrage aus dem geschätzten Token-Bedarf berechnet und bei Überlauf vergrößert … |
| `Ollama:MaxContextWindow` | `32768` | … höchstens bis hierhin |

**Modellauswahl** (Einstellungen → **KI-Modelle**, Abschnitt „Modellauswahl“): Klassifizierungsmodell, optional
eigene Modelle für Extraktion, Assistent und Bilder (leer = Klassifizierungsmodell) sowie das Embedding-Modell.
„Automatisch“ wählt das erste installierte Modell der Liste `Ollama:PreferredModels` (`gemma4:e4b`, `qwen3:8b`,
`llama3.1:8b`, `mistral`, `llama3.2:3b`) bzw. `Ollama:PreferredEmbeddingModels` (`bge-m3`, `nomic-embed-text`,
`mxbai-embed-large`). Modelle laden Sie auf derselben Seite herunter – nur nach ausdrücklicher Bestätigung.

**Modellprofile** (nur per Umgebungsvariable/appsettings): Ressourcen je Modell, z. B. für einen schwächeren Rechner

```yaml
# docker-compose.local.yml – an COMPOSE_FILE anhängen
services:
  worker:
    environment:
      Ollama__ModelProfiles__0__Model: "gemma4:e4b"
      Ollama__ModelProfiles__0__ContextWindow: "4096"
      Ollama__ModelProfiles__0__Threads: "6"
      Ollama__ModelProfiles__0__GpuLayers: "0"
      Ollama__ModelProfiles__0__KeepAlive: "30m"
```

`Threads` entspricht `num_thread`, `GpuLayers` entspricht `num_gpu` (`0` = nur CPU). Setzen Sie Profile für Web
**und** Worker, wenn der Assistent (läuft im Web) dieselben Grenzen nutzen soll.

### OCR (`Ocr`)

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `Ocr:Enabled` | `true` | Texterkennung für Scans und Bilder |
| `Ocr:Mode` | `Auto` | `Auto` = nur Seiten ohne brauchbaren Text, `Always` = immer, `Never` = nie |
| `Ocr:Languages` | `deu+eng` | Tesseract-Sprachen; im Image enthalten sind Deutsch und Englisch |
| `Ocr:Deskew` | `true` | Schief gescannte Seiten gerade ausrichten |
| `Ocr:RotatePages` | `true` | Gedrehte Seiten automatisch drehen |
| `Ocr:ThreadsPerJob` | `0` | Threads je OCR-Vorgang (`ocrmypdf --jobs`), `0` = automatisch |
| `Ocr:TimeoutSeconds` | `900` | Zeitlimit je Dokument |
| `Ocr:PageTimeoutSeconds` | `180` | Tesseract-Zeitlimit je Seite |
| `Ocr:SkipBigMegapixels` | `150` | Größere Seiten werden nicht per OCR verarbeitet |

### Verarbeitung (`Processing`)

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `Processing:IoConcurrency` | `2` | Parallele Jobs für Scan, Import und Vorschaubilder (1–16) |
| `Processing:OcrConcurrency` | `2` | Parallele Text-/OCR-Jobs (1–16) |
| `Processing:AiConcurrency` | `1` | Parallele KI-Jobs (Analyse, Embeddings; 1–8) |
| `Processing:MaxFileSizeMb` | `250` | Größere Dateien werden übersprungen |
| `Processing:FileStabilitySeconds` | `5` | Wartezeit, bis eine neue Datei als vollständig geschrieben gilt |
| `Processing:DefaultScanIntervalMinutes` | `60` | Standard-Scanintervall neuer Quellen (je Quelle änderbar) |
| `Processing:GenerateThumbnails` | `true` | Vorschaubilder erzeugen |
| `Processing:ConvertOfficeToPdf` | `true` | Office-Dokumente für die Vorschau nach PDF wandeln (LibreOffice) |
| `Processing:Paused` | `false` | Verarbeitung pausiert – umschalten auf der Seite **Verarbeitung** |

### Suche (`Search`)

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `Search:SemanticEnabled` | `true` | Bedeutungssuche über Embeddings |
| `Search:FuzzyEnabled` | `true` | Tippfehlertoleranz |
| `Search:FuzzyThreshold` | `0.45` (45 %) | Mindestähnlichkeit (`pg_trgm`) für Tippfehler-Erweiterungen |
| `Search:PageSize` | `25` | Treffer je Seite |
| `Search:ChunkSize` | `1200` | Zielgröße eines Textabschnitts (Zeichen) für semantische Suche und Assistent |
| `Search:ChunkOverlap` | `200` | Überlappung benachbarter Abschnitte |
| `Search:SemanticMinSimilarity` | `0.4` (40 %) | Mindest-Ähnlichkeit rein semantischer Treffer; modellabhängig (gemessen mit `bge-m3`, siehe [8 Suche](08-search-architecture.md)) |
| `Search:SemanticTimeoutSeconds` | `6` | Höchstwartezeit auf das Anfrage-Embedding; danach wird nur klassisch gesucht |

Ein Zeitlimit einer Modellanfrage wird nur dann als Fehlversuch gezählt, wenn der Ollama-Dienst bei einer kurzen
Statusprüfung noch erreichbar ist. Antwortet Ollama nicht, wird der Job ohne Fehlversuch verschoben. Bei erreichbarem
Dienst führen ausgeschöpfte Wiederholungen zu „KI-Fehler“; passen Sie in diesem Fall das Anfrage-Zeitlimit an oder
wählen Sie ein kleineres Modell. Der Wartebereich der semantischen Suche beträgt 1–60 Sekunden.

Änderungen an `ChunkSize`/`ChunkOverlap` gelten für neu aufbereitete Dokumente. Bestehende Dokumente gleichen Sie
unter **Einstellungen → System & Wartung → Wartung** an: Die Aktion für die semantische Suche erzeugt fehlende oder
veraltete Embeddings (nach Modellwechsel oder geänderter Abschnittsgröße) neu.

### Aufbewahrung (`Retention`)

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `Retention:ProcessingEventsDays` | `30` | Verarbeitungsprotokoll |
| `Retention:FinishedJobsDays` | `14` | Abgeschlossene Jobs |
| `Retention:AuditEventsDays` | `730` | Änderungsprotokoll (Audit) |

Dokumente selbst werden nie automatisch gelöscht.

## 5.4 Quellen, Benutzer und Modelle

Diese Daten liegen in der Datenbank und werden ausschließlich in der Oberfläche gepflegt:

- **Einstellungen → Quellen:** Ordner unter `/sources` (oder der Eingang) mit Name, Pfad, aktiv/inaktiv, Unterordner
  einbeziehen, Echtzeitüberwachung, Scanintervall, Ein-/Ausschlussmustern und optional einer verwalteten Kopie der
  Originale; beim Eingang zusätzlich, ob importierte Dateien liegen bleiben oder nach `processed` verschoben werden.
  Details: [14 Benutzerhandbuch](14-user-guide.md).
- **Einstellungen → Benutzer:** Konten mit den Rollen Administrator, Benutzer und Leser.
- **Einstellungen → KI-Modelle:** Verbindung, Modellauswahl, Downloads.
- **Einstellungen → System & Wartung:** Datensicherungsstatus, Versionen, Datenbank, Speicherorte und -belegung,
  Worker-Zustand sowie Wartungsaktionen (z. B. Rückstände nachholen, Embeddings neu aufbauen, Papierkorb leeren).

## 5.5 Ersteinrichtungscode

Vor der ersten Benutzeranlage ist ein einmaliger Einrichtungscode erforderlich, damit nicht ein anderes Gerät im
Heimnetz die Einrichtung vor Ihnen abschließt. `scripts/install.sh` zeigt einen direkten Link mit Code. Alternativ
finden Sie den Code in `<DMS_DATA_DIR>/setup-token` oder im Web-Protokoll:

```bash
docker compose logs web | grep Einrichtungscode
```

Nach erfolgreicher Ersteinrichtung wird der Code ungültig.
