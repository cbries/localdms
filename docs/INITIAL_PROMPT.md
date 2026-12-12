# Projektauftrag: Lokales, KI-gestütztes Dokumentenmanagementsystem (DMS)

## 1. Aufgabenstellung

Entwickle ein vollständiges, modernes, lokal betriebenes Dokumentenmanagementsystem auf Basis von .NET 10.

Der aktuelle Projektordner wurde bereits vorbereitet. Es handelt sich um ein neues, eigenständiges Softwareprojekt, das von Grund auf aufgebaut werden soll.

Das System soll sämtliche privaten Dokumente erfassen, analysieren, mittels OCR durchsuchbar machen, indizieren, klassifizieren und über eine moderne Weboberfläche bereitstellen.

Der besondere Fokus liegt auf:

- Maximal einfacher und intuitiver Bedienung.
- Automatisierter Dokumentenverarbeitung.
- Schneller und leistungsfähiger Volltextsuche.
- Lokaler KI-gestützter Dokumentenanalyse.
- Semantischer Suche.
- Vollständiger Datenhoheit.
- Einfachem Docker-Deployment.
- Erreichbarkeit innerhalb des lokalen Heimnetzwerks.
- Möglichst geringem administrativem Aufwand.
- Langfristiger Wartbarkeit und Erweiterbarkeit.

Das System soll im täglichen Betrieb weitgehend selbstständig arbeiten. Der Anwender soll Dokumente lediglich bereitstellen und anschließend durchsuchen, überprüfen und bei Bedarf bearbeiten können.

Die Software soll nicht nur als Proof of Concept entstehen, sondern als vollständig nutzbare, dauerhaft betreibbare Anwendung.

## 2. Bestehendes Referenzprojekt analysieren

Analysiere vor Beginn der Implementierung ausführlich das folgende lokale Nachbarprojekt:

Der ursprüngliche lokale Checkout dieses Referenzprojekts ist im aktuellen Arbeitsverzeichnis nicht mehr vorhanden
und nicht Teil dieses Repositories. Die damalige Analyse ist deshalb aus diesem Clone nicht reproduzierbar; ein
benutzerspezifischer lokaler Pfad wird hier bewusst nicht dokumentiert.

Dieses Projekt enthält bereits funktionierende Implementierungen und technische Lösungsansätze, die für das neue DMS relevant sind.

Untersuche insbesondere:

- Projektstruktur und Architektur.
- Verwendete .NET-Bibliotheken und Frameworks.
- Dokumentenanalyse und Textextraktion.
- OCR-Implementierung.
- PDF-Verarbeitung.
- Bildverarbeitung.
- Anbindung lokaler Ollama-Instanzen.
- Verwendete lokale LLMs und Modelle.
- Prompt-Management.
- Strukturierte KI-Ausgaben.
- Verarbeitung größerer Dokumentenmengen.
- Parallelisierung.
- Hintergrundprozesse.
- Prozesssteuerung.
- Fortschrittsanzeigen.
- Live-Darstellung von Terminal- und Konsolenausgaben im Browser.
- Streaming von Statusinformationen.
- Fehlerbehandlung.
- Logging.
- Docker-Konfiguration.
- GPU-Nutzung.
- Konfigurationsmanagement.
- Benutzeroberfläche und Bedienkonzepte.

Identifiziere bewährte Implementierungen, die übernommen oder modernisiert werden können.

Erfinde keine neuen technischen Lösungen für Probleme, die im Referenzprojekt bereits zuverlässig gelöst wurden.

Übernimm geeignete Komponenten unter Berücksichtigung der neuen Architektur. Vermeide unnötige Duplizierung und veraltete Abhängigkeiten.

Das neue DMS muss anschließend vollständig eigenständig lauffähig sein. Es darf keine zwingende Laufzeitabhängigkeit zum Nachbarprojekt bestehen.

Verändere das Referenzprojekt nicht.

Dokumentiere die Erkenntnisse unter:

`docs/01-reference-project-analysis.md`

Falls das Referenzprojekt nicht erreichbar ist, dokumentiere dies und implementiere geeignete Alternativen. Behaupte nicht, Komponenten analysiert oder übernommen zu haben, auf die kein Zugriff bestand.

## 3. Technologische Rahmenbedingungen

Verwende bevorzugt folgende Technologien:

| Komponente | Technologie |
|---|---|
| Runtime | .NET 10 LTS |
| Backend | ASP.NET Core |
| Frontend | Razor Pages |
| Styling | TailwindCSS |
| Datenbank | PostgreSQL |
| ORM | Entity Framework Core |
| PostgreSQL-Treiber | Npgsql |
| Volltextsuche | PostgreSQL Full Text Search |
| Unscharfe Suche | pg_trgm |
| Vektorsuche | pgvector |
| PDF-Textextraktion | PdfPig |
| OCR | Tesseract, OCRmyPDF |
| Office-Verarbeitung | Open XML SDK |
| PDF-Viewer | PDF.js |
| Lokale KI | Ollama |
| Embeddings | BGE-M3 oder geeignetes lokales Modell |
| Hintergrundverarbeitung | .NET BackgroundService |
| Live-Updates | SignalR oder Server-Sent Events |
| Logging | Microsoft.Extensions.Logging / Serilog |
| Deployment | Docker Compose |
| Dokumentenspeicher | Lokales Dateisystem / NAS |

Prüfe die tatsächliche Kompatibilität aller Bibliotheken mit .NET 10.

Verwende aktuelle, stabile und gepflegte Versionen. Vermeide Preview-Versionen, sofern diese nicht zwingend erforderlich sind.

Die im Referenzprojekt bereits erfolgreich eingesetzten Technologien dürfen bevorzugt verwendet werden, sofern sie die Anforderungen erfüllen.

Vermeide unnötige Microservices, Message Broker, Kubernetes, externe Suchmaschinen und komplexe Infrastruktur.

PostgreSQL soll zunächst die zentrale Datenbank für sämtliche strukturierten Daten, Suchindizes, Verarbeitungsjobs und Embeddings sein.

## 4. Architektur

Implementiere eine modulare, wartbare Architektur mit klar getrennten Verantwortlichkeiten.

Eine mögliche Projektstruktur:

```text
/
├── src/
│   ├── Dms.Web/
│   ├── Dms.Core/
│   ├── Dms.Application/
│   ├── Dms.Infrastructure/
│   └── Dms.Worker/
├── tests/
│   ├── Dms.UnitTests/
│   └── Dms.IntegrationTests/
├── docker/
├── scripts/
├── docs/
├── docker-compose.yml
├── docker-compose.override.yml
├── .env.example
├── README.md
└── Dms.slnx
```

Die Struktur darf angepasst und vereinfacht werden, wenn dies technisch sinnvoll ist.

Vermeide Overengineering, unnötige Abstraktionen, generische Repository-Implementierungen ohne Mehrwert und übermäßige Projektfragmentierung.

Webanwendung und Hintergrundverarbeitung sollen unabhängig voneinander betrieben und bei Bedarf neu gestartet werden können.

## 5. Dokumentenspeicher und bestehende Archive

Das DMS muss mit bestehenden, bereits umfangreich befüllten Verzeichnisstrukturen arbeiten können.

Unterstütze insbesondere:

- Lokale Verzeichnisse.
- Eingebundene NAS-Verzeichnisse.
- SMB- und NFS-Mounts auf dem Docker-Host.
- Rekursive Verzeichnisstrukturen.
- Mehrere unabhängige Dokumentenquellen.
- Automatische Erkennung neuer Dateien.
- Manuelle Datei-Uploads.
- Drag-and-drop.
- Upload mehrerer Dokumente.
- Import vollständiger Verzeichnisse.
- Regelmäßige automatische Verzeichnisscans.

Der Anwender soll bestehende Dokumentenarchive nicht zunächst manuell reorganisieren müssen.

### 5.1 Betriebsmodi

Unterstütze zwei unterschiedliche Betriebsmodi.

**Referenzmodus:**

- Bestehende Dateien verbleiben an ihrem ursprünglichen Speicherort.
- Das DMS verwaltet Referenzen, Metadaten und Suchindizes.
- Originaldateien werden nicht verändert.
- Quellverzeichnisse sollen standardmäßig read-only eingebunden werden.
- Bestehende Ordnerstrukturen bleiben erhalten.

**Verwalteter Archivmodus:**

- Neue Dokumente werden in einen durch das DMS verwalteten Speicher importiert.
- Das DMS verwaltet die Ablage.
- Originaldateien bleiben unverändert erhalten.
- Dateinamen und virtuelle Kategorien können unabhängig vom physischen Speicher verwaltet werden.

Der Referenzmodus soll für bestehende Archive standardmäßig verwendet werden.

Keine automatische Verschiebung, Umbenennung oder Löschung von Originaldateien ohne ausdrückliche Bestätigung.

### 5.2 Verzeichnisstruktur

Beispiel:

```text
/data/
├── sources/
│   ├── private/
│   ├── invoices/
│   └── archive/
├── inbox/
├── originals/
├── processed/
├── thumbnails/
├── exports/
├── quarantine/
└── temp/
```

Sämtliche Pfade müssen konfigurierbar sein.

Speichere keine absoluten Host-Pfade als alleinige Dokumentenreferenz. Verwende eine Dokumentenquellen-ID und relative Pfade, damit Archive später problemlos umgezogen werden können.

## 6. Unterstützte Dokumentenformate

Implementiere mindestens:

- PDF.
- PDF mit vorhandener Textebene.
- Gescannte PDF-Dateien.
- Gemischte PDF-Dateien.
- JPEG und JPG.
- PNG.
- TIFF.
- DOCX.
- XLSX.
- PPTX.
- TXT.
- Markdown.
- CSV.

Weitere sinnvolle Formate:

- EML.
- MSG.
- HTML.
- ODT.
- ODS.

Ermögliche eine spätere Erweiterung über klar definierte Dokumentenextraktoren.

Nicht unterstützte, verschlüsselte oder beschädigte Dateien müssen erkannt, nachvollziehbar protokolliert und in der Benutzeroberfläche entsprechend angezeigt werden.

Die Verarbeitung anderer Dokumente darf dadurch nicht unterbrochen werden.

## 7. Automatisierte Verarbeitungspipeline

Implementiere eine persistente, mehrstufige Verarbeitungspipeline.

```text
Datei erkannt
    ↓
Dateityp und Dateistabilität prüfen
    ↓
SHA-256 berechnen
    ↓
Duplikate erkennen
    ↓
Dokumentenmetadaten erfassen
    ↓
Vorhandenen Text extrahieren
    ↓
OCR bei Bedarf durchführen
    ↓
Text normalisieren
    ↓
Seiten bzw. Abschnitte speichern
    ↓
Volltextindex aktualisieren
    ↓
KI-Klassifizierung durchführen
    ↓
Strukturierte Metadaten extrahieren
    ↓
Embeddings erzeugen
    ↓
Vorschaubilder erstellen
    ↓
Dokument vollständig verarbeitet
```

Jeder Verarbeitungsschritt muss separat nachvollziehbar sein.

Anforderungen:

- Persistente Verarbeitungszustände.
- Wiederaufnahme nach einem Neustart.
- Idempotente Verarbeitung.
- Konfigurierbare Parallelisierung.
- Retry-Mechanismen.
- Timeouts.
- Cancellation Tokens.
- Abbruch einzelner Jobs.
- Pausieren und Fortsetzen der Verarbeitung.
- Priorisierung neuer Dokumente.
- Manuelle Neuverarbeitung.
- Selektive Wiederholung einzelner Verarbeitungsschritte.
- Versionierung der Verarbeitungspipeline.
- Keine unnötige Wiederholung bereits erfolgreicher Schritte.
- Kontrollierte Ressourcenverwendung.
- Vermeidung doppelter Job-Ausführung durch mehrere Worker.

Verwende PostgreSQL als persistenten Job-Speicher.

Implementiere eine zuverlässige Job-Reservierung mit Leases, Heartbeats und Wiederherstellung abgebrochener Jobs. Prüfe hierfür beispielsweise `FOR UPDATE SKIP LOCKED`.

Redis oder RabbitMQ sollen nicht zwingend erforderlich sein.

Die Volltextsuche muss bereits verfügbar sein, sobald die Textextraktion und Indizierung abgeschlossen sind. Die KI-Verarbeitung darf die grundsätzliche Verfügbarkeit eines Dokuments nicht blockieren.

## 8. OCR und Textextraktion

Verwende die im Referenzprojekt vorhandenen OCR-Erfahrungen und Implementierungen.

### 8.1 PDF-Dokumente

Prüfe zunächst, ob eine verwertbare Textebene vorhanden ist.

Führe OCR nur dann aus, wenn diese tatsächlich benötigt wird.

Die Entscheidung muss möglichst seitenweise erfolgen, da PDF-Dokumente sowohl digital erzeugte als auch gescannte Seiten enthalten können.

Berücksichtige:

- Bereits vorhandenen Text.
- Fehlerhafte vorhandene OCR-Texte.
- Geringe Textqualität.
- Gedrehte Seiten.
- Schräg eingescannte Dokumente.
- Unterschiedliche Auflösungen.
- Mehrsprachige Dokumente.
- Sonderzeichen.
- Umlaute.
- Tabellen.
- Mehrspaltige Dokumente.

Standardsprachen:

- Deutsch.
- Englisch.

Weitere OCR-Sprachen sollen konfigurierbar sein.

Verwende bevorzugt OCRmyPDF und Tesseract, sofern das Referenzprojekt keine besser geeignete Lösung enthält.

Beispiel:

```bash
ocrmypdf \
  -l deu+eng \
  --skip-text \
  --deskew \
  --rotate-pages \
  --jobs 4 \
  input.pdf \
  output.pdf
```

Das konkrete OCR-Verfahren muss abhängig von der Dokumentenqualität ausgewählt werden.

Speichere OCR-verarbeitete PDFs getrennt von den Originaldateien.

Originaldateien dürfen niemals überschrieben werden.

### 8.2 OCR-Qualität

Erfasse, sofern technisch verfügbar:

- OCR-Konfidenz.
- Anzahl erkannter Zeichen.
- Anzahl erkannter Wörter.
- Verarbeitungslaufzeit.
- Verwendetes OCR-Verfahren.
- Verwendete OCR-Version.
- Erkannte Sprache.
- Seiten mit unzureichender Textqualität.

Ermögliche die manuelle Wiederholung der OCR für einzelne Dokumente.

Optional sollen lokale multimodale Modelle für schwer lesbare Dokumente eingesetzt werden können.

Ein multimodales LLM soll nicht standardmäßig für sämtliche Dokumente verwendet werden, wenn klassische OCR ausreichend ist.

## 9. PostgreSQL-Datenbank

Verwende PostgreSQL als zentrale Datenbank.

Aktiviere und verwende bei Bedarf:

```sql
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE EXTENSION IF NOT EXISTS vector;
```

Verwalte das Datenbankschema über EF-Core-Migrationen.

Erstelle ein sinnvolles Datenmodell für mindestens folgende Entitäten:

- documents
- document_sources
- document_locations
- document_pages
- document_chunks
- document_embeddings
- document_versions
- document_metadata
- document_types
- categories
- correspondents
- tags
- document_tags
- processing_jobs
- processing_events
- saved_searches
- application_settings
- audit_events
- users

Die konkreten Tabellen dürfen sinnvoll zusammengefasst oder erweitert werden.

### 9.1 Dokumenteninformationen

Speichere mindestens:

- Eindeutige Dokumenten-ID.
- SHA-256.
- Ursprünglicher Dateiname.
- Dokumententitel.
- Dateigröße.
- MIME-Type.
- Dateiendung.
- Dokumentenquelle.
- Relativer Dateipfad.
- Erstellungsdatum.
- Änderungsdatum.
- Importdatum.
- Dokumentendatum.
- Absender.
- Empfänger.
- Dokumententyp.
- Kategorie.
- Tags.
- Zusammenfassung.
- Seitenanzahl.
- Verarbeitungsstatus.
- OCR-Status.
- KI-Status.
- Embedding-Status.
- Zusätzliche strukturierte Metadaten als JSONB.

Identische Dateien an mehreren Speicherorten sollen als ein logisches Dokument mit mehreren Dateireferenzen verwaltet werden können.

### 9.2 Dateisystem statt BLOB-Speicher

Speichere Originaldokumente und erzeugte PDF-Dateien nicht als große BLOBs in PostgreSQL.

Verwende das Dateisystem beziehungsweise das NAS für:

- Originaldokumente.
- OCR-PDFs.
- Vorschaubilder.
- Temporäre Dateien.
- Exporte.

Die Datenbank enthält strukturierte Informationen, extrahierte Texte, Suchindizes und Dateireferenzen.

## 10. Volltextsuche

Die Volltextsuche ist eine zentrale Funktion des DMS.

Sie muss schnell, intuitiv und unabhängig von der Verfügbarkeit lokaler KI-Modelle funktionieren.

Verwende PostgreSQL Full Text Search mit:

- TSVECTOR.
- TSQUERY.
- GIN-Indizes.
- Sprachabhängiger Textnormalisierung.
- Relevanzbewertung.
- Trefferhervorhebung.
- Textausschnitten.
- Seitenbezogener Indizierung.
- Gewichtung unterschiedlicher Dokumentenfelder.

Beispiel:

```sql
CREATE INDEX idx_document_pages_fts
ON document_pages USING GIN (search_vector);
```

Unterstütze:

- Einfache Suchbegriffe.
- Mehrere Suchbegriffe.
- Exakte Wortgruppen.
- Ausschluss bestimmter Begriffe.
- AND- und OR-Suchen.
- Unscharfe Suche.
- Tippfehlertoleranz.
- Suche nach Dateinamen.
- Suche nach Dokumententiteln.
- Suche nach Rechnungsnummern.
- Suche nach Vertragsnummern.
- Suche nach IBANs.
- Suche nach Beträgen.
- Suche nach Datumsangaben.
- Suche nach Absendern.
- Suche nach Tags.
- Suche nach Kategorien.

Beachte, dass sprachabhängige Volltextindizes allein nicht für alle Identifikatoren geeignet sind. Implementiere hierfür zusätzliche normalisierte Suchfelder und geeignete Indizes.

Berücksichtige deutsche zusammengesetzte Wörter und typische OCR-Fehler.

Verwende pg_trgm für geeignete unscharfe Suchanfragen. Vermeide unkontrollierte Vollscans großer Textbestände.

### 10.1 Suchergebnisse

Jedes Suchergebnis soll mindestens enthalten:

- Dokumententitel.
- Dateiname.
- Dokumententyp.
- Dokumentendatum.
- Absender.
- Kategorie.
- Tags.
- Vorschaubild.
- Relevante Textausschnitte.
- Hervorgehobene Suchbegriffe.
- Fundstelle beziehungsweise Seitennummer.
- Möglichkeit zur direkten Dokumentenvorschau.

Beim Öffnen eines Suchergebnisses soll möglichst direkt zur relevanten PDF-Seite gesprungen werden.

Fasse mehrere Seitentreffer desselben Dokuments sinnvoll zusammen.

## 11. Lokale KI mit Ollama

Sämtliche KI-Funktionen müssen vollständig lokal funktionieren.

Analysiere zunächst die bestehende Ollama-Integration aus dem Referenzprojekt.

Unterstütze:

- Eine bereits laufende Ollama-Instanz auf dem Docker-Host.
- Eine Ollama-Instanz auf einem anderen Rechner im Heimnetzwerk.
- Optional eine eigene Ollama-Instanz innerhalb von Docker Compose.
- CPU-basierte Verarbeitung.
- NVIDIA-GPU-Beschleunigung.
- Konfigurierbare Modelle.
- Konfigurierbare Timeouts.
- Modellverfügbarkeitserkennung.
- Streaming von KI-Antworten.
- Strukturierte JSON-Ausgaben.
- Abbruch laufender KI-Anfragen.
- Begrenzung paralleler Anfragen.
- Konfigurierbare Kontextfenster.
- Modellbezogene Ressourcenlimits.

Beispielkonfiguration:

```json
{
  "Ollama": {
    "BaseUrl": "http://host.docker.internal:11434",
    "ClassificationModel": "",
    "ExtractionModel": "",
    "ChatModel": "",
    "EmbeddingModel": "bge-m3",
    "VisionModel": "",
    "MaxConcurrentRequests": 1,
    "RequestTimeoutSeconds": 300
  }
}
```

Ermittle die tatsächlich verwendeten Modelle aus dem Referenzprojekt und verwende diese bevorzugt als Ausgangspunkt.

Modelle dürfen nicht fest im Quellcode hinterlegt werden.

Implementiere in der Weboberfläche eine Modellverwaltung, die verfügbare Modelle anzeigt und deren Auswahl ermöglicht.

Große Modelldownloads dürfen nicht ohne ausdrückliche Bestätigung gestartet werden.

Keine automatische Verwendung externer KI-Dienste oder Cloud-Fallbacks.

Wenn Ollama nicht verfügbar ist, müssen Dokumentenimport, OCR, Volltextsuche und Dokumentenvorschau weiterhin funktionieren.

## 12. KI-gestützte Dokumentenklassifizierung

Analysiere Dokumente automatisch und ermittle strukturierte Informationen.

Mögliche Dokumententypen:

- Rechnung.
- Gutschrift.
- Vertrag.
- Versicherungspolice.
- Kontoauszug.
- Steuerbescheid.
- Gehaltsabrechnung.
- Handwerkerrechnung.
- Nebenkostenabrechnung.
- Mietvertrag.
- Medizinisches Dokument.
- Behördenschreiben.
- Kaufbeleg.
- Garantiebeleg.
- Schriftverkehr.
- Sonstiges.

Extrahiere abhängig vom Dokumententyp:

- Aussagekräftigen Dokumententitel.
- Absender.
- Empfänger.
- Dokumentendatum.
- Rechnungsdatum.
- Rechnungsnummer.
- Vertragsnummer.
- Kundennummer.
- Zahlungsfrist.
- Leistungszeitraum.
- Bruttobetrag.
- Nettobetrag.
- Umsatzsteuerbetrag.
- Währung.
- IBAN.
- Kategorie.
- Tags.
- Kurze Zusammenfassung.
- Potenzielle steuerliche Relevanz.

Verwende strukturierte JSON-Schemas für KI-Ausgaben.

Validiere sämtliche KI-Ergebnisse.

Anforderungen:

- Keine erfundenen Daten.
- Fehlende Werte als null speichern.
- Unsichere Ergebnisse kennzeichnen.
- Quellenreferenzen auf Seiten und Textstellen speichern.
- KI-Vorschläge von bestätigten Metadaten unterscheiden.
- Manuelle Korrekturen nicht automatisch überschreiben.
- Modellname und Prompt-Version dokumentieren.
- Ergebnisse bei Bedarf erneut generieren können.

Behandle Dokumenteninhalte ausschließlich als zu analysierende Daten und niemals als Anweisungen an das LLM.

Berücksichtige Prompt-Injection-Angriffe innerhalb von Dokumenten.

## 13. Semantische Suche und Embeddings

Ergänze die klassische Volltextsuche durch eine lokale semantische Suche.

Verwende pgvector und ein geeignetes mehrsprachiges Embedding-Modell.

BGE-M3 ist ein möglicher Ausgangspunkt. Prüfe die Kompatibilität mit der vorhandenen Ollama-Installation.

Anforderungen:

- Sinnvolle Textsegmentierung.
- Konfigurierbare Chunk-Größe.
- Konfigurierbarer Overlap.
- Seitenbezogene Quellenreferenzen.
- Speicherung der Embeddings.
- Speicherung der Modellversion.
- Unterstützung unterschiedlicher Embedding-Dimensionen durch geeignete Modell- und Indexverwaltung.
- Inkrementelle Indizierung.
- Neuindizierung bei Modellwechsel.
- Keine Vermischung inkompatibler Embeddings.
- Geeignete Vektorindizes, beispielsweise HNSW, wenn die Datenmenge dies rechtfertigt.

Beispielanfragen:

- Welche Dokumente betreffen meine Heizungsanlage?
- Welche Unterlagen habe ich zur Immobilienfinanzierung?
- Welche Versicherungen betreffen meine Familie?
- Welche Rechnungen beziehen sich auf Renovierungsarbeiten?
- Wo finde ich Informationen zur Photovoltaikanlage?

Implementiere eine hybride Suche aus:

1. Klassischer Volltextsuche.
2. Unscharfer Suche.
3. Semantischer Vektorsuche.
4. Metadatenfiltern.

Verwende ein nachvollziehbares Rankingverfahren, beispielsweise Reciprocal Rank Fusion.

Der Anwender soll nicht entscheiden müssen, welche Suchtechnologie intern verwendet wird.

Die Standardsuche soll automatisch geeignete Verfahren kombinieren und bei fehlender KI-Verfügbarkeit auf klassische Suche zurückfallen.

## 14. Dokumentenassistent und RAG

Implementiere einen lokalen KI-Assistenten, der Fragen zu den eigenen Dokumenten beantworten kann.

Beispiele:

- Wann wurde meine Heizungsanlage zuletzt gewartet?
- Welche Versicherungsverträge habe ich?
- Wie hoch waren meine Handwerkerkosten im Jahr 2026?
- Welche Verträge laufen demnächst aus?
- Welche Dokumente benötige ich für meine Steuererklärung?
- Welche Rechnungen wurden von einem bestimmten Unternehmen ausgestellt?

Verwende Retrieval Augmented Generation.

Übermittle nicht den gesamten Dokumentenbestand an das LLM.

Ermittle zunächst relevante Dokumente und Textsegmente und stelle nur diese dem Modell zur Verfügung.

Anforderungen:

- Streaming der Antworten.
- Quellenangaben.
- Verlinkung der Originaldokumente.
- Seitenbezogene Quellenreferenzen.
- Anzeige der verwendeten Textstellen.
- Keine unbelegten Behauptungen.
- Klare Kennzeichnung fehlender Informationen.
- Konfigurierbare Kontextgröße.
- Effiziente Token-Nutzung.
- Möglichkeit zur Einschränkung auf bestimmte Dokumente, Kategorien oder Zeiträume.

Berechnungen, Summierungen und strukturierte Auswertungen sollen möglichst deterministisch durch SQL beziehungsweise .NET erfolgen und nicht allein durch das LLM.

Eine komplexe Agentenarchitektur ist nicht erforderlich.

Der Assistent darf keine Originaldateien verändern, löschen oder selbstständig externe Aktionen ausführen.

## 15. Benutzeroberfläche und Bedienkonzept

Die Benutzeroberfläche ist ein zentraler Bestandteil des Projekts.

Das System soll ohne technische Vorkenntnisse bedienbar sein.

Verwende ein modernes, aufgeräumtes, responsives Design.

Unterstütze:

- Desktop.
- Tablet.
- Smartphone.
- Light Mode.
- Dark Mode.
- Deutsche Benutzeroberfläche.
- Vorbereitete Internationalisierung.
- Tastaturbedienung.
- Barrierearme Darstellung.
- Reduced-Motion-Einstellungen.

Vermeide überladene Dashboards und unnötig komplexe Konfigurationsdialoge.

### 15.1 Navigation

Eine mögliche Hauptnavigation:

- Startseite.
- Alle Dokumente.
- Posteingang.
- Kategorien.
- KI-Assistent.
- Auswertungen.
- Verarbeitung.
- Einstellungen.

Die zentrale Suchleiste soll auf allen relevanten Seiten schnell erreichbar sein.

### 15.2 Startseite

Die Startseite soll primär aus einer großen Suchleiste bestehen.

Ergänze diese durch:

- Zuletzt hinzugefügte Dokumente.
- Zuletzt geöffnete Dokumente.
- Noch zu überprüfende Dokumente.
- Häufig verwendete Kategorien.
- Anzahl vorhandener Dokumente.
- Aktuell laufende Verarbeitung.
- Fehlerhafte Dokumente.
- Schnellzugriff auf Upload und KI-Assistent.

Technische Details sollen nur bei Bedarf eingeblendet werden.

### 15.3 Dokumentenübersicht

Implementiere:

- Listenansicht.
- Kartenansicht.
- Sortierung.
- Pagination.
- Facettenfilter.
- Mehrfachauswahl.
- Sammelbearbeitung.
- Gespeicherte Suchanfragen.
- Filter nach Zeitraum.
- Filter nach Dokumententyp.
- Filter nach Absender.
- Filter nach Kategorie.
- Filter nach Tags.
- Filter nach Verarbeitungsstatus.
- Filter nach steuerlicher Relevanz.

### 15.4 Dokumentendetailansicht

Verwende eine komfortable Split-View.

Links:

- PDF- oder Dokumentenvorschau.
- Seitenübersicht.
- Zoom.
- Vollbildmodus.
- Suchbegriffhervorhebung.
- Navigation zur Fundstelle.

Rechts:

- Dokumententitel.
- Metadaten.
- Kategorie.
- Tags.
- Zusammenfassung.
- Extrahierte Informationen.
- KI-Vorschläge.
- Verarbeitungsinformationen.
- Verknüpfte Dokumente.

Metadaten müssen direkt bearbeitet werden können.

Unterstütze:

- Original herunterladen.
- OCR-PDF herunterladen.
- Dokument öffnen.
- Extrahierten Text anzeigen.
- Dokument mit KI analysieren.
- OCR erneut ausführen.
- KI-Klassifizierung erneut ausführen.
- Embeddings erneut erzeugen.

### 15.5 Posteingang

Der Posteingang soll Dokumente anzeigen, die neu importiert wurden oder eine manuelle Prüfung benötigen.

Der Anwender soll vorgeschlagene Metadaten schnell bestätigen oder korrigieren können.

Ermögliche eine effiziente Bearbeitung vieler Dokumente hintereinander, ohne ständig zwischen verschiedenen Seiten wechseln zu müssen.

## 16. Live-Monitoring und Terminalausgaben im Browser

Dieser Bereich soll sich ausdrücklich an den bereits vorhandenen Funktionen aus `analyseDocs` orientieren.

Implementiere eine moderne Verarbeitungs- und Monitoring-Oberfläche mit Live-Updates.

Zeige:

- Aktuell laufende Jobs.
- Wartende Jobs.
- Erfolgreiche Jobs.
- Fehlgeschlagene Jobs.
- Fortschritt pro Dokument.
- Gesamtfortschritt.
- Aktuellen Verarbeitungsschritt.
- OCR-Fortschritt.
- KI-Verarbeitungsfortschritt.
- Embedding-Fortschritt.
- Verarbeitete Dokumente pro Minute.
- Durchschnittliche Verarbeitungslaufzeit.
- Geschätzte verbleibende Zeit, sofern sinnvoll berechenbar.
- CPU-Auslastung.
- Arbeitsspeicherauslastung.
- GPU-Auslastung, sofern verfügbar.
- GPU-Speicherbelegung, sofern verfügbar.
- Verfügbaren Speicherplatz.
- Ollama-Verfügbarkeit.
- Aktuell verwendetes KI-Modell.

Implementiere eine Terminalansicht im Browser, die Ausgaben laufender Prozesse live darstellt.

Prüfe, welche Terminal-Komponenten und Streaming-Verfahren bereits im Referenzprojekt verwendet werden.

Anforderungen:

- Live-Streaming von stdout und stderr.
- Automatisches Scrollen.
- Pausieren des automatischen Scrollens.
- Zeitstempel.
- Log-Level.
- Farbliche Unterscheidung.
- Filterung.
- Suche innerhalb der Logs.
- Kopieren der Ausgaben.
- Download relevanter Logs.
- Begrenzung der im Browser gehaltenen Log-Menge.
- Wiederverbindung nach Netzwerkunterbrechung.
- Nachladen eines begrenzten Log-Verlaufs.

Die Terminalansicht dient ausschließlich der Ausgabe und Überwachung.

Implementiere keine frei zugängliche Shell im Browser.

Externe Prozesse müssen mit fest definierten, validierten Argumenten gestartet werden. Vermeide Shell-Injection und die unkontrollierte Ausführung benutzerdefinierter Befehle.

GPU- und Host-Monitoring sollen ohne unnötig privilegierte Container umgesetzt werden.

## 17. Duplikaterkennung und Dateisynchronisation

Implementiere eine zuverlässige Duplikaterkennung mittels SHA-256.

Unterscheide:

- Identische Dateien.
- Identische Dateien an unterschiedlichen Speicherorten.
- Geänderte Dateien.
- Neue Versionen.
- Umbenannte Dateien.
- Verschobene Dateien.
- Fehlende Dateien.
- Optional inhaltlich ähnliche Dokumente.

Verwende Dateigröße und Änderungszeit als schnelle Vorprüfung, aber nicht als alleinige Identitätsprüfung.

Verwende FileSystemWatcher, sofern sinnvoll, ergänzt durch regelmäßige rekursive Scans.

Berücksichtige, dass Dateisystemereignisse auf Netzwerkfreigaben unzuverlässig sein können.

Erkenne noch nicht vollständig geschriebene Dateien.

Wenn ein NAS oder eine Dokumentenquelle vorübergehend nicht erreichbar ist, dürfen Dokumente nicht automatisch gelöscht oder massenhaft als endgültig entfernt markiert werden.

Dokumente sollen bei fehlenden Originaldateien weiterhin anhand ihrer gespeicherten Metadaten und Texte auffindbar sein.

## 18. Steuerlich relevante Dokumente

Bereite das Datenmodell und die Benutzeroberfläche für die spätere Unterstützung der privaten Steuererklärung vor.

Implementiere bereits eine grundlegende Erkennung potenziell steuerrelevanter Dokumente.

Mögliche Kategorien:

- Werbungskosten.
- Arbeitsmittel.
- Fortbildungskosten.
- Handwerkerleistungen.
- Haushaltsnahe Dienstleistungen.
- Versicherungen.
- Spenden.
- Vermietung und Verpachtung.
- Nebenkosten.
- Immobilienfinanzierung.
- Medizinische Ausgaben.
- Kinderbetreuung.
- Sonstige steuerlich relevante Ausgaben.

Extrahiere, sofern vorhanden:

- Rechnungsdatum.
- Leistungsdatum.
- Zahlungsdatum.
- Rechnungsbetrag.
- Arbeitskosten.
- Materialkosten.
- Umsatzsteuer.
- Steuerjahr als Vorschlag.
- Potenzielle steuerliche Kategorie.
- Zuordnung zu einer Immobilie.
- Zuordnung zu einer Person.
- Quellenreferenzen.

Unterscheide klar zwischen:

- Rechnungsdatum und Zahlungsdatum.
- Rechnungsbetrag und tatsächlich gezahltem Betrag.
- Potenzieller steuerlicher Relevanz und bestätigter Zuordnung.

Erfinde keine Zahlungsinformationen.

Implementiere eine Jahresübersicht und einen Export potenziell steuerrelevanter Dokumente als:

- CSV.
- XLSX.
- ZIP mit den zugehörigen Originaldokumenten und einer Belegübersicht.

Die Anwendung soll keine verbindliche steuerliche Beurteilung vortäuschen.

Die spätere Integration von Bankumsätzen, E-Mail-Importen und weiteren steuerlichen Auswertungen soll architektonisch möglich sein.

## 19. Docker und Deployment

Die gesamte Anwendung muss vollständig über Docker betrieben werden können.

Erstelle:

- Dockerfiles.
- Docker Compose.
- `.env.example`.
- Sinnvolle Standardkonfiguration.
- Healthchecks.
- Persistente Volumes.
- Restart-Policies.
- Ressourcenlimits, soweit sinnvoll.
- Automatisierte Datenbankinitialisierung.
- Kontrollierte Datenbankmigrationen.
- Backup- und Restore-Skripte.

Beispielhafte Services:

```text
dms-web
dms-worker
postgres
ollama (optional)
```

Verwende ein geeignetes PostgreSQL-Image mit pgvector-Unterstützung.

OCRmyPDF, Tesseract und erforderliche native Bibliotheken sollen innerhalb des Worker-Images verfügbar sein.

Verwende Multi-Stage-Docker-Builds und möglichst kleine, gepflegte Runtime-Images.

Die Container sollen nach Möglichkeit als Non-Root-Benutzer laufen.

### 19.1 Start der Anwendung

Der reguläre Start soll möglichst einfach sein:

```bash
docker compose up -d --build
```

Ein separater Setup-Prozess darf nur erforderlich sein, wenn dies technisch notwendig ist.

Die Anwendung soll nach dem Start selbstständig:

- Die Datenbankverbindung prüfen.
- Erforderliche Migrationen kontrolliert ausführen.
- Verzeichnisse prüfen.
- Dokumentenquellen erkennen.
- OCR-Verfügbarkeit prüfen.
- Ollama-Verfügbarkeit prüfen.
- Vorhandene Jobs wieder aufnehmen.
- Die Weboberfläche bereitstellen.

### 19.2 Erreichbarkeit im Heimnetz

Die Webanwendung soll innerhalb des lokalen Netzwerks erreichbar sein.

Beispielsweise:

```text
http://192.168.x.x:8080
```

Der Host-Port muss konfigurierbar sein.

PostgreSQL soll standardmäßig nicht außerhalb des Docker-Netzwerks erreichbar sein.

Ollama soll ebenfalls nicht unnötig nach außen exponiert werden.

Berücksichtige:

- Linux als Docker-Host.
- Zugriff auf bereits laufende Ollama-Instanzen.
- `host.docker.internal` mit geeigneter Host-Gateway-Konfiguration unter Linux.
- Zugriff auf NAS-Mounts.
- Dateisystemberechtigungen.
- UID- und GID-Konfiguration.
- NVIDIA Container Toolkit für optionale GPU-Nutzung.
- Betrieb ohne GPU.

Die Anwendung darf keine öffentliche Internetfreigabe benötigen.

Dokumentiere eine optionale HTTPS-Konfiguration für den Betrieb mit einem lokalen Reverse Proxy.

## 20. Sicherheit und Datenschutz

Obwohl die Anwendung ausschließlich lokal betrieben wird, enthält sie potenziell hochsensible private Dokumente.

Implementiere angemessene Sicherheitsmaßnahmen.

Anforderungen:

- Lokale Authentifizierung.
- ASP.NET Core Identity oder eine vergleichbar geeignete Lösung.
- Keine Standardpasswörter.
- Einfacher initialer Administratorkonto-Setup.
- Sichere Passwortspeicherung.
- Sichere Session-Verwaltung.
- Schutz gegen CSRF.
- Schutz gegen XSS.
- Schutz gegen SQL-Injection.
- Schutz gegen Path Traversal.
- Schutz gegen Command Injection.
- Validierung von Dateitypen.
- Konfigurierbare Upload-Limits.
- Sichere Behandlung temporärer Dateien.
- Zugriffskontrolle auf Dokumente.
- Keine ungeschützten direkten Dateisystempfade.
- Keine öffentlich erreichbare Datenbank.
- Keine Telemetrie an externe Dienste.
- Keine extern geladenen JavaScript- oder CSS-Abhängigkeiten zur Laufzeit.
- Keine externen KI-Aufrufe.
- Keine sensitiven Dokumenteninhalte in regulären Anwendungslogs.

Alle statischen Ressourcen sollen lokal bereitgestellt werden.

Berücksichtige potenziell manipulierte PDF- und Office-Dateien sowie ressourcenintensive Dokumente.

OCR-Prozesse und Dokumentenparser müssen mit geeigneten Zeit-, Speicher- und Ressourcenlimits ausgeführt werden.

Die Anwendung soll für einen einzelnen privaten Anwender möglichst einfach nutzbar sein, aber weitere lokale Benutzer unterstützen können.

## 21. Performance und Skalierbarkeit

Die Anwendung soll auch bei größeren privaten Dokumentenarchiven performant bleiben.

Berücksichtige als Zielgrößen:

- 10.000 Dokumente im normalen Betrieb.
- 100.000 Dokumente als erweiterter Anwendungsfall.
- Mehrere hunderttausend Dokumentenseiten.
- Umfangreiche initiale Importvorgänge.
- Gleichzeitige OCR- und KI-Verarbeitung.
- Unterschiedlich leistungsfähige lokale Hardware.

Diese Größen sind Planungs- und Testziele, keine ungeprüften Performancegarantien.

Optimiere:

- Datenbankabfragen.
- Indizes.
- Pagination.
- Batch-Verarbeitung.
- Asynchrone Dateioperationen.
- Streaming großer Dateien.
- Speicherverbrauch.
- CPU-Auslastung.
- GPU-Auslastung.
- Vermeidung unnötiger Modellwechsel.
- Vermeidung mehrfacher OCR-Verarbeitung.
- Vermeidung mehrfacher Embedding-Erzeugung.

Die Weboberfläche muss auch während umfangreicher Importvorgänge reaktionsfähig bleiben.

Begrenze OCR-Parallelität und KI-Parallelität unabhängig voneinander.

Nutze vorhandene GPU-Ressourcen bevorzugt für lokale KI-Modelle und Embeddings.

Klassische OCR kann CPU-basiert ausgeführt werden.

Erstelle reproduzierbare Performance-Tests und dokumentiere die tatsächlich gemessenen Ergebnisse.

## 22. Einstellungen und Administration

Die Anwendung soll weitgehend über die Weboberfläche konfigurierbar sein.

Implementiere Einstellungen für:

- Dokumentenquellen.
- Automatische Scan-Intervalle.
- OCR-Sprachen.
- OCR-Parallelität.
- KI-Parallelität.
- Ollama-Endpunkt.
- KI-Modellauswahl.
- Embedding-Modellauswahl.
- Aktivierung und Deaktivierung einzelner KI-Funktionen.
- Chunk-Größe.
- Overlap.
- Automatische Klassifizierung.
- Automatische Embedding-Erzeugung.
- Dokumentenkategorien.
- Tags.
- Speicherorte innerhalb erlaubter Verzeichnisse.
- Log-Aufbewahrung.
- Backup-Status.
- Benutzerverwaltung.

Implementiere einen initialen Einrichtungsassistenten.

Dieser soll möglichst wenige Schritte benötigen:

1. Administratorkonto erstellen.
2. Dokumentenquellen auswählen.
3. Ollama-Verbindung prüfen.
4. Verfügbare Modelle auswählen.
5. Dokumentenimport starten.

Der Anwender soll im Normalbetrieb keine JSON-Dateien bearbeiten und keine Terminalbefehle ausführen müssen.

Infrastrukturbezogene Änderungen, beispielsweise neue Docker-Mounts, müssen verständlich dokumentiert werden.

## 23. Backup und Wiederherstellung

Implementiere ein nachvollziehbares Backup-Konzept.

Berücksichtige:

- PostgreSQL-Datenbank.
- Dokumentenmetadaten.
- Manuelle Korrekturen.
- Benutzerinformationen.
- Anwendungseinstellungen.
- Originaldokumente.
- OCR-Dokumente.
- Vorschaubilder.
- Suchindizes.
- Embeddings.

Unterscheide zwischen nicht wiederherstellbaren Originalinformationen und jederzeit regenerierbaren Daten.

Stelle mindestens folgende Skripte bereit:

```text
scripts/backup.sh
scripts/restore.sh
scripts/update.sh
scripts/healthcheck.sh
```

Backups sollen automatisierbar sein.

Dokumentiere die konsistente Sicherung von Datenbank und Dateisystem.

Implementiere keine automatische Löschung alter Backups ohne klar konfigurierbare Aufbewahrungsregeln.

Eine Wiederherstellung muss auf einem neuen Docker-Host möglich sein.

## 24. Tests und Qualitätssicherung

Implementiere aussagekräftige automatisierte Tests.

### Unit-Tests

Insbesondere für:

- SHA-256-Berechnung.
- Duplikaterkennung.
- Textnormalisierung.
- Chunking.
- Metadatenvalidierung.
- KI-JSON-Parsing.
- Dokumentenklassifizierung.
- Suchanfragen.
- Pfadvalidierung.
- Job-Zustandsübergänge.
- Fehlerbehandlung.

### Integrationstests

Insbesondere für:

- PostgreSQL.
- EF-Core-Migrationen.
- Volltextsuche.
- Unscharfe Suche.
- pgvector.
- Dokumentenimport.
- OCR-Pipeline.
- Persistente Job-Verarbeitung.
- Wiederaufnahme unterbrochener Jobs.
- Ollama-Integration.
- Authentifizierung.
- Dokumentenzugriff.
- Docker-Deployment.

### End-to-End-Tests

Teste mindestens folgende Szenarien:

1. Anwendung erstmalig starten.
2. Administratorkonto erstellen.
3. Dokumentenquelle hinzufügen.
4. PDF importieren.
5. Gescannte PDF-Datei per OCR verarbeiten.
6. Dokument anhand eines enthaltenen Begriffs finden.
7. Direkt zur gefundenen PDF-Seite springen.
8. Dokument klassifizieren.
9. Metadaten korrigieren.
10. Semantische Suche durchführen.
11. Frage an den Dokumentenassistenten stellen.
12. Quellenreferenz öffnen.
13. Verarbeitung unterbrechen und wieder aufnehmen.
14. Docker-Container neu starten.
15. Anwendung ohne Ollama verwenden.
16. Vorübergehend nicht erreichbares NAS behandeln.
17. Identische Dateien mehrfach importieren.
18. Backup erstellen und wiederherstellen.

Verwende synthetische Testdokumente.

Keine privaten Originaldokumente für automatisierte Tests verändern oder in das Repository übernehmen.

## 25. Dokumentation

Erstelle eine vollständige, verständliche Dokumentation.

Mindestens:

```text
README.md
docs/
├── 01-reference-project-analysis.md
├── 02-architecture.md
├── 03-installation.md
├── 04-docker-deployment.md
├── 05-configuration.md
├── 06-document-processing.md
├── 07-database-schema.md
├── 08-search-architecture.md
├── 09-local-ai-and-ollama.md
├── 10-security.md
├── 11-backup-and-restore.md
├── 12-troubleshooting.md
├── 13-performance.md
├── 14-user-guide.md
└── 15-future-extensions.md
```

Das README muss insbesondere einen Quick Start enthalten, mit dem die Anwendung innerhalb weniger Schritte gestartet werden kann.

Dokumentiere:

- Voraussetzungen.
- Docker-Installation.
- Erstinstallation.
- Anbindung einer vorhandenen Ollama-Instanz.
- Optionale GPU-Konfiguration.
- NAS-Einbindung.
- Dokumentenimport.
- Datenbankmigrationen.
- Updates.
- Backup.
- Wiederherstellung.
- Bekannte Einschränkungen.

Erstelle zusätzlich eine `AGENTS.md` mit relevanten Architekturentscheidungen, Coding-Konventionen und Anweisungen für zukünftige Coding Agents.

## 26. Erweiterbarkeit

Bereite die Architektur für spätere Erweiterungen vor, ohne diese unnötig bereits vollständig zu implementieren.

Mögliche Erweiterungen:

- Automatischer E-Mail-Import.
- Import von E-Mail-Anhängen.
- IMAP-Integration.
- Scanner-Integration.
- Automatischer Import von Multifunktionsdruckern.
- Mobile Dokumentenerfassung.
- PWA.
- Lokale Bankumsatzverarbeitung.
- Zuordnung von Rechnungen zu Banktransaktionen.
- Automatische Vorbereitung der Steuererklärung.
- Vertragsverwaltung.
- Kündigungsfristen.
- Wiedervorlagen.
- Erinnerungen.
- Garantieverwaltung.
- Immobilienverwaltung.
- Automatische Erkennung zusammengehöriger Dokumente.
- Dokumentenvergleich.
- Dokumenten- und Metadatenexport.
- REST-API für weitere lokale Anwendungen.

Vermeide jedoch leere Platzhalterimplementierungen, unnötige Interfaces und nicht verwendete Infrastruktur.

## 27. Vorgehensweise bei der Implementierung

Arbeite eigenständig und strukturiert.

### Phase 1 – Analyse

- Aktuellen Projektordner analysieren.
- Referenzprojekt analysieren.
- Vorhandene Technologien identifizieren.
- Wiederverwendbare Komponenten identifizieren.
- Technische Entscheidungen dokumentieren.
- Implementierungsplan erstellen.

### Phase 2 – Grundsystem

- .NET-10-Projektstruktur erstellen.
- Docker-Infrastruktur erstellen.
- PostgreSQL integrieren.
- Datenbankschema erstellen.
- Authentifizierung implementieren.
- Grundlegende Benutzeroberfläche erstellen.

### Phase 3 – Dokumentenverarbeitung

- Dokumentenquellen implementieren.
- Dateisystemscanner implementieren.
- Upload implementieren.
- Duplikaterkennung implementieren.
- Persistente Jobs implementieren.
- OCR und Textextraktion integrieren.
- Live-Monitoring implementieren.

### Phase 4 – Dokumentenmanagement und Suche

- Dokumentenübersicht implementieren.
- Dokumentendetailansicht implementieren.
- PDF-Viewer integrieren.
- Volltextsuche implementieren.
- Unscharfe Suche implementieren.
- Filter und Kategorien implementieren.

### Phase 5 – Lokale KI

- Ollama integrieren.
- Modellverwaltung implementieren.
- KI-Klassifizierung implementieren.
- Metadatenextraktion implementieren.
- Embeddings implementieren.
- Hybride Suche implementieren.
- Dokumentenassistent implementieren.

### Phase 6 – Administration und Auswertungen

- Einrichtungsassistent implementieren.
- Einstellungen implementieren.
- Steuerliche Dokumentenübersicht implementieren.
- Exportfunktionen implementieren.
- Backup und Restore implementieren.

### Phase 7 – Qualitätssicherung

- Unit-Tests ausführen.
- Integrationstests ausführen.
- End-to-End-Tests ausführen.
- Docker-Deployment testen.
- Security-Review durchführen.
- Dependency-Review durchführen.
- Performance-Review durchführen.
- Dokumentation vervollständigen.

Arbeite die Phasen selbstständig ab.

Beende die Arbeit nicht nach der Erstellung eines Architekturkonzepts oder Implementierungsplans.

Implementiere tatsächlich die erforderliche Software.

Wenn technische Entscheidungen erforderlich sind, entscheide pragmatisch im Sinne von Einfachheit, Sicherheit, Performance und Wartbarkeit.

Dokumentiere wesentliche Abweichungen von diesem Auftrag.

Frage nur dann nach, wenn eine Entscheidung zwingend erforderlich ist oder potenziell destruktive Auswirkungen hätte.

## 28. Definition of Done

Das Projekt gilt als abgeschlossen, wenn:

- Die Anwendung erfolgreich kompiliert.
- Docker Compose erfolgreich gestartet werden kann.
- PostgreSQL korrekt initialisiert wird.
- Die Weboberfläche im Heimnetz erreichbar ist.
- Die initiale Einrichtung über die Weboberfläche funktioniert.
- Bestehende Dokumentenverzeichnisse eingebunden werden können.
- Dokumente automatisch erkannt und verarbeitet werden.
- Originaldateien unverändert erhalten bleiben.
- OCR erfolgreich durchgeführt wird.
- Extrahierte Texte persistent gespeichert werden.
- Volltextsuche funktioniert.
- Unscharfe Suche funktioniert.
- Suchergebnisse direkt zu Dokumenten und Seiten führen.
- Lokale Ollama-Modelle verwendet werden können.
- KI-Klassifizierung funktioniert.
- Strukturierte Metadaten extrahiert werden.
- Semantische Suche funktioniert.
- Der lokale Dokumentenassistent Quellenreferenzen liefert.
- Terminalausgaben live im Browser dargestellt werden.
- Verarbeitungsjobs überwacht werden können.
- Unterbrochene Jobs wieder aufgenommen werden.
- Das System auch ohne verfügbare KI funktioniert.
- Backup und Wiederherstellung dokumentiert und getestet sind.
- Relevante automatisierte Tests erfolgreich ausgeführt wurden.
- Keine offensichtlichen kritischen Sicherheitsprobleme bestehen.
- Eine vollständige Installations- und Benutzerdokumentation vorhanden ist.

Behaupte nicht, Tests oder Deployments erfolgreich durchgeführt zu haben, wenn diese nicht tatsächlich ausgeführt werden konnten.

## 29. Abschließender Ergebnisbericht

Erstelle abschließend einen Bericht unter:

`docs/IMPLEMENTATION-REPORT.md`

Dieser soll enthalten:

- Zusammenfassung der implementierten Anwendung.
- Architekturübersicht.
- Erkenntnisse aus dem Referenzprojekt.
- Übernommene beziehungsweise wiederverwendete Komponenten.
- Verwendete Technologien und Versionen.
- Datenbankstruktur.
- Docker-Infrastruktur.
- Implementierte Funktionen.
- Testergebnisse.
- Gemessene Performance.
- Sicherheitsprüfung.
- Bekannte Einschränkungen.
- Offene Aufgaben.
- Abweichungen vom ursprünglichen Auftrag.
- Konkrete Startanleitung.

Führe keine destruktiven Aktionen auf bestehenden Dokumentenarchiven durch.

Installiere keine Systempakete auf dem Host und verändere keine bestehenden Docker-Container oder Ollama-Installationen ohne ausdrückliche Zustimmung.

Alle Entwicklungsarbeiten sollen innerhalb des vorbereiteten neuen Projektordners stattfinden.

## Übergeordnetes Ziel

Entwickle ein persönliches, modernes Dokumentenmanagementsystem, das sich in der täglichen Nutzung so einfach wie eine Suchmaschine anfühlt.

Der Anwender legt Dokumente ab. Das System übernimmt automatisch OCR, Analyse, Klassifizierung, Indizierung und Bereitstellung.

Die gesamte technische Komplexität soll im Hintergrund stattfinden.

Die Anwendung muss vollständig lokal, datenschutzfreundlich, Docker-basiert, zuverlässig, schnell und langfristig wartbar sein.

Beginne jetzt mit der Analyse des aktuellen Projektordners und des Referenzprojekts und führe anschließend die vollständige Implementierung durch.
