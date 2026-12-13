# Dokumentverarbeitung

Dieses Kapitel beschreibt, wie HomeDMS Dateien erfasst und importiert, wie daraus Text und OCR entstehen und wie der Suchindex aufgebaut wird. Außerdem erfahren Sie, wie die KI-Schritte angestoßen werden und wie Sie die Verarbeitung überwachen und steuern. Die eigentliche Arbeit erledigt der Worker-Dienst ([`Dms.Worker`](../src/Dms.Worker/)). Die Web-Anwendung stellt nur Jobs ein, nimmt Uploads entgegen und zeigt den Fortschritt an.

## Überblick

Jeder Arbeitsschritt ist ein persistenter Job in der PostgreSQL-Tabelle `processing_jobs`. Die Verarbeitung übersteht deshalb Neustarts und Abstürze: Unterbrochene Jobs werden automatisch fortgesetzt (siehe [Persistente Jobs](#persistente-jobs)).

```text
 Archivordner / Eingangsordner                        Upload im Browser
              │                                               │
              ▼                                               │
 Quelle scannen: Größe + Änderungszeit vergleichen,           │
 keine Inhalte lesen                                          │
              │ neue und geänderte Dateien                    │
              ▼                                               ▼
 Import: Datei stabil? SHA-256, Duplikate, Signaturprüfung, ggf. verwaltete Kopie
              │                                       Dokumentstatus „Wartet“
              ▼
 Text & OCR: Textebene lesen, Seitenqualität bewerten, OCR nur wo nötig
              │                                       „In Verarbeitung“
              ▼
 Suchindex: Seiten, Abschnitte (Chunks), Kennungen, Sprache
              │                                       „Durchsuchbar“
              ├──► Vorschaubild (erste Seite als PNG)
              ├──► KI-Analyse (Ollama)
              └──► Embeddings (Ollama)                „Fertig“, sobald keine KI-Schritte mehr ausstehen
```

Sobald ein Dokument den Status „Durchsuchbar“ hat, finden Sie es über die Volltextsuche, auch wenn KI-Analyse und Embeddings noch fehlen. Das Vorschaubild hat keinen Einfluss auf den Status.

| Dokumentstatus (Code) | Anzeige | Bedeutung |
|---|---|---|
| `Pending` | Wartet | Importiert, die Textextraktion steht noch aus |
| `Processing` | In Verarbeitung | Textextraktion bzw. OCR läuft |
| `Searchable` | Durchsuchbar | Text ist indexiert; KI-Analyse oder Embeddings stehen noch aus |
| `Completed` | Fertig | Kein Verarbeitungsschritt mehr offen |
| `Failed` | Fehler | Endgültig fehlgeschlagen; die Fehlermeldung steht am Dokument |

## Dokumentquellen

### Quellarten

| Art (Code) | Anzeige in der Quellenliste | Verhalten |
|---|---|---|
| `Reference` | „Archiv (nur lesen)“ | Vorhandener Ordner, z. B. auf einem NAS. Die Dateien bleiben an ihrem Ort und werden nur gelesen. |
| `Inbox` | „Eingangsordner“ | Für neue Dokumente, z. B. vom Scanner. Jede Datei wird als verwaltete Kopie nach `originals/` übernommen. |
| `Managed` | „Verwaltet (Uploads)“ | Interner Speicher für Browser-Uploads. Er wird nicht gescannt und lässt sich weder anlegen noch bearbeiten. |

Quellen verwalten Sie als Administrator unter **Einstellungen → Quellen**. Im Editor wählen Sie zwischen „Archiv“ („Nur lesen, Dateien bleiben am Ort“) und „Eingang“ („Neue Dokumente, z. B. vom Scanner“). Beim ersten Start legt HomeDMS zwei Systemquellen an ([`DbInitializer.cs`](../src/Dms.Infrastructure/Data/DbInitializer.cs)):

- „Uploads“ (`Managed`) für Browser-Uploads;
- „Eingang“ (`Inbox`) mit dem Ordner `/data/inbox`. Unterordner werden einbezogen, der Ordner wird live überwacht und alle 5 Minuten gescannt, die Dateien bleiben nach dem Import liegen.

Art und Ordner einer Systemquelle bleiben fest, und Systemquellen lassen sich nicht entfernen. Die übrigen Optionen von „Eingang“ können Sie ändern.

### Freigegebene Verzeichnisse

Eine Quelle darf nur innerhalb freigegebener Verzeichnisse liegen ([`StorageOptions.cs`](../src/Dms.Infrastructure/Settings/StorageOptions.cs)):

- Ist `Storage:AllowedSourceRoots` gesetzt, sind diese Verzeichnisse und der Eingangsordner freigegeben.
- Andernfalls sind `Storage:SourcesPath` (Standard `/data/sources`) und der Eingangsordner freigegeben.

`docker-compose.yml` setzt `Storage__SourcesPath=/sources`. Dorthin wird der Host-Ordner `DMS_SOURCES_DIR` (Standard `./sources`) **schreibgeschützt** eingebunden. Wie Sie weitere Ordner einbinden, steht in [Docker-Betrieb](04-docker-deployment.md) und [Konfiguration](05-configuration.md).

Beim Speichern einer Quelle prüft HomeDMS ([`SourceManager.cs`](../src/Dms.Infrastructure/Processing/SourceManager.cs)):

- Der Ordner muss existieren.
- Er darf kein internes Datenverzeichnis des DMS sein.
- Er darf sich nicht mit einer anderen Quelle überschneiden („Überlappende Quellen würden Dateien doppelt erfassen.“).

Liegt eine bestehende Quelle später außerhalb der Freigaben, etwa nach einer Konfigurationsänderung, endet ihr Scan mit dem Quellstatus „Fehler“.

### Optionen einer Quelle

| Feld im Editor | Bedeutung |
|---|---|
| Name | Eindeutiger Anzeigename, höchstens 200 Zeichen |
| Ordner („Durchsuchen …“) | Wurzelordner der Quelle |
| „Aktiv“ | Deaktivierte Quellen werden nicht gescannt; ihre Dokumente bleiben erhalten |
| „Unterordner einbeziehen“ | Unterordner werden mitgescannt |
| „Live überwachen“ | Änderungen werden über Dateisystem-Ereignisse erkannt (siehe [Scannen](#scannen-und-synchronisation)). Für Netzlaufwerke (SMB/NFS) empfiehlt der Editor, zusätzlich ein Scan-Intervall zu nutzen |
| „Regelmäßiger Scan“ | Intervall in Minuten (0 = aus, höchstens 10080). Neue Quellen übernehmen den Wert von „Standard-Scanintervall neuer Quellen“ (60) |
| „Sicherheitskopie im DMS ablegen“ | Nur bei Archiv: Jede Datei wird zusätzlich als Kopie unter `originals/` abgelegt |
| „Nach dem Import“ | Nur bei Eingang: „Datei liegen lassen“ oder „In den Ordner „processed“ verschieben“ |
| „Dateimuster (optional)“ | „Nur diese Dateien“ und „Ausschließen“, jeweils höchstens 2000 Zeichen |

Folgende Aktionen stoßen sofort einen vollständigen Scan an: eine Quelle anlegen, eine Quelle aktivieren, ihren Ordner ändern oder „Jetzt scannen“ wählen.

**Dateimuster** sind Glob-Muster relativ zum Quellordner, z. B. `*.pdf` oder `Rechnungen/**/*.pdf`.

- Mehrere Muster trennen Sie durch Zeilenumbruch, `;` oder `,`.
- Ein Muster ohne `/`, das nicht mit `**` beginnt, gilt in allen Unterordnern: Aus `*.pdf` wird `**/*.pdf`.
- Unter Linux wird Groß-/Kleinschreibung unterschieden. `*.pdf` erfasst also keine Dateien mit der Endung `.PDF`.
- Ist „Nur diese Dateien“ leer, gelten alle Dateien als eingeschlossen.

**Quelle entfernen:** Wartende Jobs der Quelle werden abgebrochen. Dokumente, die nur in dieser Quelle liegen und keine verwaltete Kopie haben, kommen in den Papierkorb. Die Dateien selbst bleiben unangetastet. Legen Sie die Quelle später erneut an, werden die Dateien wieder zugeordnet.

### Was nicht importiert wird

Folgende Einträge überspringt der Scanner vollständig ([`SourceScanner.cs`](../src/Dms.Infrastructure/Processing/SourceScanner.cs), [`PathGuard.cs`](../src/Dms.Core/Security/PathGuard.cs)):

- symbolische Links (werden nie verfolgt), versteckte Dateien (Punktdateien) und Dateien mit System-Attribut;
- Sperr- und Systemdateien: `~$*` (Office-Sperrdateien), `.~lock*`, `._*`, `.DS_Store`, `Thumbs.db`, `desktop.ini`;
- unvollständige Downloads und Temporärdateien: `*.tmp`, `*.part`, `*.crdownload`;
- die Ordner `@eaDir`, `#recycle`, `$RECYCLE.BIN`, `System Volume Information`, `lost+found` und `node_modules` sowie alle Ordner, deren Name mit einem Punkt beginnt.

Folgende Dateien zählt der Scanner nur und importiert sie nicht:

- Dateien, die durch die Dateimuster ausgeschlossen sind;
- Dateien mit nicht unterstützter Endung (siehe [Unterstützte Formate](#unterstützte-formate));
- leere Dateien (0 Byte);
- Dateien über der „Maximalen Dateigröße“.

Diese Dateien gelten nicht als fehlend. Der letzte Scanbericht erscheint in der Quellenliste, mit den Zählern, den nicht unterstützten Endungen samt Beispielen und den Hinweisen zu einzelnen Dateien.

### Upload im Browser

Benutzer mit der Rolle „Benutzer“ oder „Administrator“ laden Dateien über die Schaltfläche „Hochladen“ im Kopfbereich hoch oder ziehen sie per Drag & Drop auf die Seite. Pro Upload sind höchstens 200 Dateien erlaubt, jede höchstens so groß wie die „Maximale Dateigröße“.

Die Web-Anwendung importiert den Upload sofort selbst ([`Files.cs`](../src/Dms.Web/Infrastructure/Files.cs), `DocumentImporter.ImportUploadAsync`). Duplikate werden deshalb direkt gemeldet: „Dieses Dokument ist bereits vorhanden: „{Titel}“.“ Lag dieses Dokument im Papierkorb, wird es wiederhergestellt.

Neue Dokumente landen in der Quelle „Uploads“ unter `{yyyy-MM}/{Dateiname}` und werden mit der höchsten Priorität verarbeitet. Mögliche Ergebnisse: „Importiert“, „Bereits vorhanden“, „Wiederhergestellt“ und „Abgelehnt“, z. B. bei unbekanntem Format, leerer Datei, Überschreitung der Größe oder ungültiger Signatur.

## Scannen und Synchronisation

Ein Scan liest keine Dateiinhalte. Er vergleicht Pfad, Größe und Änderungszeit (Toleranz unter 2 Sekunden) mit dem letzten bekannten Stand. Für neue und geänderte Dateien plant er Import-Jobs ein. Für jeden Pfad gibt es dabei höchstens einen offenen Import-Job.

Drei Mechanismen lösen Scans aus:

- **Startscan und regelmäßige Scans** ([`ScanScheduler.cs`](../src/Dms.Worker/Services/ScanScheduler.cs)): Beim Start des Workers wird jede aktive Quelle (außer „Uploads“) vollständig gescannt. Danach prüft der Worker jede Minute, welche Quellen fällig sind. Eine Quelle, die noch nie vollständig gescannt wurde oder offline ist, wird alle 5 Minuten erneut versucht. Alle anderen werden nach ihrem Intervall gescannt; bei Intervall 0 gibt es nur Startscan, Live-Überwachung und manuelle Scans.
- **Live-Überwachung** ([`SourceWatcherService.cs`](../src/Dms.Worker/Services/SourceWatcherService.cs)): Dateisystem-Ereignisse werden gesammelt, bis 3 Sekunden Ruhe herrscht, spätestens aber nach 30 Sekunden. Dann wird ein Teil-Scan für genau die betroffenen Pfade eingeplant. Bei mehr als 2000 Pfaden, bei einem Pufferüberlauf oder bei einem Fehler der Überwachung wird stattdessen vollständig gescannt. Lässt sich die Überwachung nicht einrichten, protokolliert der Worker „Änderungsüberwachung für … nicht möglich (…). Es wird nur periodisch gescannt.“
- **Manuell**: „Jetzt scannen“ in der Quellenliste.

**Schutz vor Fehlalarmen** (z. B. wenn ein NAS nicht eingehängt ist):

- Ist der Quellordner nicht erreichbar, erhält die Quelle den Status „Offline“. Es wird nichts als fehlend markiert, und der Scan wird alle 5 Minuten wiederholt.
- Bricht ein Scan mit einem Ein-/Ausgabefehler ab, gilt er als unvollständig (Quellstatus „Fehler“). Auch dann wird nichts als fehlend markiert.
- Nach einem vollständigen Scan markiert HomeDMS höchstens max(50; 30 % der vorhandenen Dateien) Dateien als fehlend ([`MissingFilePolicy.cs`](../src/Dms.Core/Scanning/MissingFilePolicy.cs)). Fehlen mehr, bleibt alles unverändert. Die Quelle erhält dann den Status „Warnung“ mit dem Hinweis „… Aus Sicherheitsgründen wurden sie nicht als fehlend markiert – bitte prüfen, ob die Quelle vollständig verfügbar ist.“
- Löschungen, die die Live-Überwachung meldet, werden nach einer direkten Existenzprüfung sofort als fehlend markiert.

**Fundorte:** Ein Dokument kann an mehreren Orten liegen. Im Dokumentdetail zeigt der Reiter „Verlauf“ unter „Fundorte“ jeden Ort mit „vorhanden“ oder „fehlt“, „zuletzt gesehen …“ und gegebenenfalls „fehlt seit …“. Taucht eine fehlende Datei unverändert wieder auf, gilt sie wieder als vorhanden. Ein fehlender Fundort löscht kein Dokument: Es bleibt mit Text und Metadaten erhalten.

## Import

Der Import ([`DocumentImporter.cs`](../src/Dms.Infrastructure/Processing/DocumentImporter.cs)) läuft in dieser Reihenfolge:

1. **Stabilität:** Ist die Datei jünger als die „Wartezeit für neue Dateien“ (5 Sekunden), wird der Import verschoben („Datei wird noch geschrieben – Import wird verschoben.“).
2. **Größe:** Dateien über der „Maximalen Dateigröße“ werden abgelehnt. In der Praxis überspringt sie meist schon der Scan (siehe [Was nicht importiert wird](#was-nicht-importiert-wird)).
3. **SHA-256:** Die Datei wird vollständig gehasht. Ändern sich Größe oder Änderungszeit währenddessen, wird der Import verschoben („Datei hat sich während des Imports verändert.“).
4. **Abgleich** über Hash und Fundort:

| Situation | Ergebnis |
|---|---|
| Gleicher Ort, gleicher Inhalt | Unverändert |
| Bekannter Inhalt an einem neuen Ort | Duplikat: Das vorhandene Dokument erhält einen zusätzlichen Fundort, es wird kein zweites Dokument angelegt |
| Bekannter Inhalt, alter Ort derselben Quelle existiert nicht mehr | Verschoben bzw. umbenannt: Der Fundort wird umgehängt, Metadaten und KI-Ergebnisse bleiben erhalten |
| Inhalt gehört zu einem Dokument im Papierkorb | Nur der Fundort wird vermerkt; das Dokument wird nicht erneut importiert |
| Gleicher Ort, neuer Inhalt, der schon zu einem anderen Dokument gehört | Der Fundort wird zu diesem Dokument umgehängt („Neuer Inhalt entspricht einem vorhandenen Dokument.“) |
| Gleicher Ort, neuer Inhalt | Neue Version desselben Dokuments, wenn das bisherige Dokument an keinem weiteren Ort mehr vorhanden ist und nicht im Papierkorb liegt; manuelle Angaben bleiben erhalten, der Text wird neu extrahiert. Sonst entsteht ein eigenes Dokument („Neue Version als eigenes Dokument angelegt.“) |
| Unbekannter Inhalt | Neues Dokument; der Titel wird aus dem Dateinamen gebildet |

5. **Signaturprüfung** (nur bei neuen Dokumenten und Uploads): Die ersten 8 KB müssen zur Endung passen. Ein PDF braucht z. B. `%PDF-` in den ersten 1024 Bytes, Office-Open-XML- und OpenDocument-Dateien müssen ZIP-Archive sein, `.doc/.xls/.ppt/.msg` OLE-Dateien, und Textformate dürfen keine NUL-Bytes enthalten. Kennwortgeschützte DOCX-, XLSX- und PPTX-Dateien werden als „verschlüsselt oder kennwortgeschützt“ erkannt. Schlägt die Prüfung fehl, entsteht ein Dokument mit dem Status „Fehler“ und einer verständlichen Meldung; ein Upload wird stattdessen abgelehnt.
6. **Verwaltete Kopie:** Bei Eingangsquellen, bei Archivquellen mit „Sicherheitskopie im DMS ablegen“ und bei Uploads wird die Datei nach `originals/` kopiert: zuerst in eine temporäre Datei, dann mit Prüfsummenkontrolle an ihren Platz. Identischer Inhalt wird nur einmal gespeichert.
7. **Eingang mit „In den Ordner „processed“ verschieben“:** Nach dem Import wird die Datei nach `processed/{yyyy-MM}/{relativer Pfad}` verschoben. Vorhandene Dateien werden nie überschrieben; bei Namensgleichheit wird „ (1)“, „ (2)“ … angehängt. Dateien mit ungültiger Signatur kommen in diesem Modus stattdessen nach `quarantine/{yyyy-MM}/…`, ebenso Dateien, die erst beim Import das Größenlimit überschreiten. In der Einstellung „Datei liegen lassen“ bleiben auch solche Dateien im Eingangsordner.

Dateien in Archivquellen verändert, verschiebt oder löscht HomeDMS nie. Für die Verarbeitung verwendet HomeDMS bevorzugt die verwaltete Kopie, sonst den zuletzt gesehenen vorhandenen Fundort mit passender Dateigröße. Ist kein Original erreichbar und liegt die Quelle offline, wartet die Textextraktion 15 Minuten und versucht es dann erneut. Andernfalls schlägt sie mit „Die Originaldatei ist nicht mehr erreichbar …“ fehl.

## Unterstützte Formate

Maßgeblich ist die Dateiendung (Groß-/Kleinschreibung egal, [`FileFormats.cs`](../src/Dms.Core/Domain/FileFormats.cs)).

| Format | Endungen | Textgewinnung | OCR | PDF-Fassung / Vorschaubild |
|---|---|---|---|---|
| PDF | `.pdf` | Textebene je Seite (PdfPig), höchstens 5000 Seiten | Nur Seiten ohne brauchbaren Text | Vorschaubild aus dem OCR-PDF bzw. dem Original |
| Bilder | `.jpg` `.jpeg` `.png` `.tif` `.tiff` | – | OCRmyPDF, bei Fehlern Tesseract | Durchsuchbares PDF, daraus das Vorschaubild |
| Bilder | `.webp` `.bmp` `.gif` | – | Direkt mit Tesseract | Durchsuchbares PDF, daraus das Vorschaubild |
| Word, Excel, PowerPoint | `.docx` `.xlsx` `.pptx` | DOCX mit Seitenumbrüchen, XLSX je Tabellenblatt, PPTX je Folie inkl. Notizen | Nur wenn kein Text extrahiert wurde und eine PDF-Fassung vorliegt: OCR der PDF-Fassung | PDF-Fassung über LibreOffice (optional) |
| OpenDocument | `.odt` `.ods` `.odp` | Aus `content.xml`: ODS je Tabelle, ODP je Folie | Wie Office | Wie Office |
| Ältere Office-Formate, RTF | `.doc` `.xls` `.ppt` `.rtf` | Nur über die PDF-Fassung | Wenn die PDF-Fassung keinen Text enthält | PDF-Fassung über LibreOffice (immer erforderlich, unabhängig von der Einstellung) |
| Text | `.txt` `.md` `.markdown` `.csv` `.html` `.htm` | Direkt; HTML wird nur in Text umgewandelt, nie gerendert | – | – (Formatsymbol) |
| E-Mail | `.eml` `.msg` | Kopfzeilen, Nachrichtentext und Namen der Anhänge | – | – (Formatsymbol) |

Lange Texte ohne echte Seiten (Text, E-Mail, ODT und DOCX ohne Seitenumbrüche) werden in Abschnitte von etwa 4000 Zeichen aufgeteilt. Bei E-Mails wird der Betreff zum Titel, solange der Titel noch dem Dateinamen entspricht und nicht manuell gesperrt ist. Inhalte von Anhängen werden nicht extrahiert.

## Textextraktion und OCR

Der Job „Text & OCR“ ([`ExtractHandler.cs`](../src/Dms.Infrastructure/Processing/ExtractHandler.cs), [`OcrService.cs`](../src/Dms.Infrastructure/Ocr/OcrService.cs)) läuft in der Spur `Ocr`.

### Seitenqualität

Jede Seite wird bewertet ([`TextQualityAnalyzer.cs`](../src/Dms.Core/Text/TextQualityAnalyzer.cs)):

| Qualität | Kriterium |
|---|---|
| `Empty` | Keine Buchstaben oder Ziffern |
| `Poor` | Weniger als 40 Buchstaben/Ziffern, mehr als 15 % Zeichensalat (z. B. Ersatz- und Steuerzeichen oder Zeichen aus dem privaten Unicode-Bereich), Wortsalat (mindestens 20 Wörter, aber unter 1 % häufige deutsche bzw. englische Wörter bei mehr als 2 % Zeichensalat) oder eine **defekte Schriftkodierung**: Mehr als 8 % der Wörter enden auf Klein- gefolgt von Großbuchstabe („istK“, „befreitI“ – Satzzeichen wurden auf Großbuchstaben abgebildet; „GmbH“ zählt nicht) und zwar in mindestens fünf verschiedenen Wortformen – ein einzelnes, oft wiederholtes Kürzel wie „EStG“ in einer Steuerberechnung löst keinen Alarm aus. Solche Textebenen bestehen aus normalen Buchstaben, sind aber unlesbar („hontoauszug vom 2VK04K2023“); typisch für Kontoauszüge mancher Banken. |
| `Fair` | Weniger als 200 Buchstaben/Ziffern |
| `Good` | Sonst |

Bereits importierte Dokumente werden nach einer Änderung dieser Prüflogik automatisch nachbewertet: Die Wartung im Worker prüft alle 10 Minuten in Schüben von 500 Dokumenten, deren Schritt „Textextraktion“ älter als die letzte Änderung der Textqualitätsprüfung ist, die gespeicherte Textebene erneut. Gilt eine Seite nun als `Poor`, wird das Dokument wie bei „Neu verarbeiten → Vollständig“ erneut eingereiht (OCR ersetzt die Textebene, danach Suchindex, KI-Analyse und Embeddings); alle anderen werden nur auf die aktuelle Version gestempelt. Von Hand starten Sie das unter „Einstellungen → System & Wartung → Textqualität prüfen“ ([`DocumentCommands.ReviewTextQualityAsync`](../src/Dms.Infrastructure/Processing/DocumentCommands.cs)).

### Wann OCR läuft

| Einstellung „Wann OCR ausführen?“ | Verhalten bei PDFs |
|---|---|
| „Automatisch – nur Seiten ohne brauchbaren Text“ (`Auto`, Standard) | OCR nur für Seiten mit Qualität `Empty` oder `Poor` |
| „Immer – vorhandenen Text neu erkennen“ (`Always`) | OCR für alle Seiten |
| „Nie – nur vorhandene Textebenen nutzen“ (`Never`) | Keine OCR |

„OCR wiederholen“ am Dokument erkennt alle Seiten neu, sofern OCR aktiv ist und nicht auf „Nie“ steht. Den OCR-Text übernimmt HomeDMS für eine Seite nur, wenn er besser ist als die vorhandene Textebene: eine höhere Qualitätsstufe oder, bei gleicher Stufe, mehr als 1,2-mal so viele Wörter. Bei vollständiger Neuerkennung wird er immer übernommen.

| OCR-Status | Anzeige | Bedeutung |
|---|---|---|
| `NotRequired` | nicht nötig (Textebene vorhanden) | Alle Seiten haben brauchbaren Text |
| `Completed` | abgeschlossen | OCR erfolgreich |
| `Partial` | teilweise | Einzelne Seiten konnten nicht erkannt werden |
| `Failed` | fehlgeschlagen | OCR nicht möglich; vorhandener Text bleibt nutzbar |
| `Disabled` | deaktiviert | Seiten ohne Text, aber OCR ist ausgeschaltet |
| `NotApplicable` | nicht anwendbar | Format ohne OCR, z. B. Office oder E-Mail |

### OCRmyPDF und Tesseract

Für PDFs und die Bildformate JPEG, PNG und TIFF verwendet HomeDMS **OCRmyPDF** mit diesen Optionen:

- `-l <Sprachen>`, `--output-type pdf`, `--jobs <Threads>`;
- `--rotate-pages`, wenn „Seiten automatisch drehen“ aktiv ist und Tesseract-OSD installiert ist;
- `--deskew`, wenn „Schräglage korrigieren“ aktiv ist;
- `--tesseract-timeout <Zeitlimit je Seite>` und `--skip-big <Megapixel>`, sofern die installierte Version das unterstützt;
- `--invalidate-digital-signatures`: Nur die abgeleitete OCR-Kopie verliert eine eventuelle digitale Signatur, das Original bleibt unverändert;
- Seitenauswahl: Bei vollständiger Neuerkennung („Immer“, „OCR wiederholen“, Reparatur beschädigter PDFs) `--force-ocr` für alle Seiten. Sonst werden die Zielseiten mit `--pages` (z. B. `1,3-5`) ausgewählt, sofern es nicht alle Seiten sind und die installierte Version die Option kennt. Hat mindestens eine Zielseite schon (schlechten) Text, kommt `--force-ocr` zum Einsatz, sonst `--skip-text`;
- bei Fotos ohne brauchbare DPI-Angabe ein zweiter Versuch mit `--image-dpi 300`.

Exit-Code 6 bedeutet „Das PDF enthält bereits Text.“ (OCR nicht nötig). Exit-Code 8 bedeutet ein verschlüsseltes PDF: Das ist ein dauerhafter Fehler. Bei anderen Fehlern weicht HomeDMS auf **Tesseract** aus:

- PDFs: Jede Zielseite wird mit `pdftoppm` in 300 dpi gerastert und mit Tesseract erkannt (`--psm 1` mit OSD, sonst `--psm 3`). Fehlen einzelne Seiten, ist der Status „teilweise“. In diesem Fall entsteht kein durchsuchbares PDF, nur der Text wird übernommen.
- Bilder: Tesseract erzeugt PDF und TSV. Die Erkennungssicherheit wird aus der TSV-Ausgabe gelesen.

Ist „Schräglage korrigieren“ aktiv, versucht HomeDMS bei leerem oder sehr schwachem OCRmyPDF-Text
eine erneute Erkennung mit Tesseract, bei PDFs für höchstens fünf solche Seiten je Lauf. Auch direkt
mit Tesseract erkannte Seiten werden bei schwachem Text oder einer Confidence unter 50 erneut geprüft.
Dabei wird eine starke Schräglage anhand der Textzeilen geschätzt, das Bild gegebenenfalls gedreht
und erneut erkannt. Nur ein nach Umfang, Qualität und, soweit vorhanden, Confidence besseres Ergebnis
ersetzt den bisherigen OCR-Text. Die Nachbearbeitung verwendet lokal Python 3 und Pillow; fehlen diese,
meldet der Worker dies und versucht eine alternative Tesseract-Seitenanalyse ohne Drehkorrektur.
Das Original bleibt unverändert. Die OCR-PDF-Kopie kann weiterhin die ursprüngliche OCRmyPDF-Textebene
enthalten; für Suche und Text-Reiter wird das verbesserte Ergebnis verwendet.
Bereits verarbeitete Dokumente werden dafür nicht automatisch neu eingereiht; starten Sie die
OCR-Prüfung bei Bedarf am jeweiligen Dokument.

**OCR-Confidence und Suchindex:** Tesseract liefert eine seitenweise Confidence von 0 bis 100. OCR-Seiten unter 50 bleiben im gespeicherten Text sichtbar, werden aber nicht in Volltextsuche, Kennungen, Suchlexikon oder Embedding-/Assistenten-Chunks aufgenommen. Seiten ohne Confidence-Wert (insbesondere OCRmyPDF-Ergebnisse) bleiben indexiert, werden in der Textansicht aber als „Confidence unbekannt“ markiert. Bei PDF- und Bilddateien können Sie im Text-Reiter oder Dokumentmenü Seiten mit niedriger oder unbekannter Confidence gezielt erneut mit Tesseract erkennen lassen; dadurch wird die Confidence gemessen und der Index anschließend neu aufgebaut. Andere Seiten und vorhandener Text bei einem fehlgeschlagenen oder leeren OCR-Ergebnis bleiben erhalten. Das Original wird dabei nicht verändert. Confidence ist ein technischer Hinweis, keine kalibrierte Wahrscheinlichkeit für die fachliche Richtigkeit.

**Sprachen:** „Sprachen“ (Standard `deu+eng`) wird an `+`, `,` und Leerzeichen getrennt. Verwendet werden nur installierte Sprachpakete; fehlende meldet der Worker als Warnung „OCR-Sprachpakete fehlen“. Ist keine der gewünschten Sprachen installiert, nimmt HomeDMS Englisch (`eng`) bzw. das erste installierte Sprachpaket. Das Worker-Image enthält `deu`, `eng` und `osd` ([`worker.Dockerfile`](../docker/worker.Dockerfile)). Ist Tesseract nicht installiert, endet OCR mit „Tesseract ist nicht installiert – OCR nicht möglich.“

**Threads und Zeitlimits:**

- „Threads je OCR-Vorgang“ = 0 bedeutet automatisch: Anzahl der CPU-Kerne geteilt durch „Parallele OCR-Jobs“, begrenzt auf 1 bis 8.
- Ein OCRmyPDF-Lauf darf max(„Zeitlimit je Dokument“; Anzahl der zu erkennenden Seiten × 30 s) dauern.
- Beim Tesseract-Fallback gilt pro Seite das „Zeitlimit je Seite“ (mindestens 30 s), bei Bilddateien das Doppelte.
- Der gesamte Job „Text & OCR“ hat ein Zeitlimit von mindestens 45 Minuten; es steigt mit dem OCR-Zeitlimit des Dokuments.

### LibreOffice, Verschlüsselung und beschädigte Dateien

- **LibreOffice** (headless, Zeitlimit 3 Minuten) wandelt Office-Dateien in eine PDF-Fassung um (`preview.pdf`), wenn „Office-Dokumente für die Vorschau in PDF umwandeln“ aktiv ist. Bei DOCX und ODT übernimmt HomeDMS die Seitenaufteilung aus dieser PDF, wenn sie mindestens 80 % des extrahierten Textes enthält. Für `.doc`, `.xls`, `.ppt` und `.rtf` ist LibreOffice zwingend; ohne LibreOffice schlagen diese Dateien fehl. Im Worker-Image wird es standardmäßig installiert (Build-Argument `INSTALL_LIBREOFFICE`, in Compose `DMS_INSTALL_LIBREOFFICE`, Standard `true`).
- **Kennwortgeschützte PDF- und OpenDocument-Dateien** führen zu einem dauerhaften Fehler (z. B. „Das PDF ist passwortgeschützt und kann nicht gelesen werden.“). Ein erneuter Versuch hilft hier nicht.
- **Beschädigte PDFs:** Ist OCR aktiv und nicht auf „Nie“ gestellt, versucht HomeDMS eine Reparatur, indem OCRmyPDF das Dokument vollständig neu erzeugt. Einzelne unlesbare Seiten gelten als leer, werden vermerkt und kommen damit für OCR infrage. Beschädigte Office-, OpenDocument- und E-Mail-Dateien führen zu einem dauerhaften Fehler.
- **Kein Text:** Enthält ein Dokument nach allen Versuchen keinen Text, bleibt es mit dem Hinweis „Das Dokument enthält keinen erkennbaren Text.“ sichtbar und über Dateiname und Pfad auffindbar. Ist dabei die OCR fehlgeschlagen, erhält es stattdessen den Status „Fehler“ mit der Meldung der OCR. KI-Analyse und Embeddings werden in beiden Fällen übersprungen.

Ein Dokumentdatum wird nur gesetzt, wenn noch keines vorhanden ist. Dazu sucht HomeDMS auf den ersten beiden Seiten nach einem eindeutigen Datum; bei E-Mails wird sonst das Sendedatum verwendet. Gesperrte (manuell gesetzte) Felder bleiben unberührt.

## Suchindex, Vorschaubild und KI-Schritte

- **Suchindex** ([`DocumentIndexer.cs`](../src/Dms.Infrastructure/Processing/DocumentIndexer.cs)): Am Ende der Textextraktion speichert HomeDMS die Seiten, zerlegt den Text in überlappende Abschnitte (Chunks) und sammelt Kennungen wie IBANs, Rechnungs-, Vertrags-, Kunden- und Steuernummern, E-Mail-Adressen, Beträge und Datumsangaben (höchstens 2000 je Dokument). Eine IBAN mit typischem OCR-Lesefehler wird nur an sicheren Ziffernpositionen, mit höchstens zwei Korrekturen und gültiger Prüfsumme repariert; der ursprüngliche Seitentext bleibt unverändert. Außerdem erkennt HomeDMS die Sprache (Deutsch oder Englisch) und baut den gewichteten Volltextindex auf. Danach ist das Dokument „Durchsuchbar“. Details stehen in [Sucharchitektur](08-search-architecture.md).
- **Vorschaubild** (Spur `Io`): Die erste Seite wird als PNG mit 480 Pixeln gerendert (`pdftoppm`). Quelle ist das OCR-PDF, sonst die PDF-Fassung, sonst das Original-PDF. Ohne PDF zeigt die Oberfläche ein Formatsymbol bzw. das Bild selbst. Schlägt das Rendern fehl, wird nur der Schritt als Fehler markiert; das Dokument bleibt davon unberührt.
- **KI-Analyse und Embeddings** (Spur `Ai`, [`ClassificationService.cs`](../src/Dms.Infrastructure/Ai/ClassificationService.cs), [`EmbeddingService.cs`](../src/Dms.Infrastructure/Ai/EmbeddingService.cs)): Beide laufen nur, wenn die KI aktiviert ist. Embeddings werden mit etwas niedrigerer Priorität eingeplant als die KI-Analyse.
  - Ist Ollama bereits beim Abholen nicht erreichbar, ruht die KI-Spur; die Jobs bleiben wartend und verbrauchen keine Versuche. Fällt Ollama während eines Jobs aus, wird er ohne Fehlversuch um 2 Minuten verschoben.
  - Fehlt ein passendes Modell, erhält das Dokument den Status „KI nicht erreichbar“. Ist „Neue Dokumente automatisch analysieren“ eingeschaltet, reiht die Wartung des Workers solche Dokumente alle 10 Minuten mit Priorität „Hintergrund“ erneut zur KI-Analyse ein, sobald Ollama und ein Modell verfügbar sind (höchstens 2000 je Durchlauf). Das gilt auch für Dokumente, die bei ausgeschalteter KI importiert wurden.
  - Seiten mit schlechter Textqualität können optional per Bildmodell transkribiert werden.

  Mehr dazu in [Lokale KI und Ollama](09-local-ai-and-ollama.md).

Manuell bearbeitete Felder überschreibt keine Neuverarbeitung.

## Persistente Jobs

### Spuren und Parallelität

Der Worker ([`JobDispatcher.cs`](../src/Dms.Worker/Services/JobDispatcher.cs)) arbeitet drei unabhängige Warteschlangen („Spuren“) ab. Ein langer OCR-Lauf blockiert deshalb weder Importe noch KI-Jobs.

| Spur (Code) | Anzeige | Job-Typen | Parallele Jobs (Standard) |
|---|---|---|---|
| `Io` | „Import & Dateien“ | Quelle scannen, Import, Vorschau | „Parallele Import-/Datei-Jobs“ (2) |
| `Ocr` | „Text & OCR“ | Text/OCR | „Parallele OCR-Jobs“ (2) |
| `Ai` | „KI & Embeddings“ | KI-Analyse, Embeddings | „Parallele KI-Jobs“ (1) |

Neue Jobs holt der Worker mit `FOR UPDATE SKIP LOCKED` ab, nach Priorität und dann in Einstellungsreihenfolge. PostgreSQL-Benachrichtigungen wecken ihn sofort; zusätzlich fragt er alle 2 Sekunden nach. Solange die KI aktiviert, Ollama aber nicht erreichbar ist, ruht die Spur `Ai`. Ist die KI ausgeschaltet, werden KI-Jobs trotzdem abgeholt und sofort als „deaktiviert“ abgeschlossen.

| Priorität | Wert | Verwendung |
|---|---|---|
| Upload | 100 | Browser-Uploads |
| Eingang | 90 | Dateien aus Eingangsquellen |
| Manuell | 80 | „Jetzt scannen“, „Neu verarbeiten“, neue oder geänderte Quellen |
| Neue Datei | 50 | Neue und geänderte Dateien in Archivquellen, regelmäßige Scans |
| Erstimport | 10 | Erster Scan einer neuen Archivquelle |
| Hintergrund | 0 | Nachholen von KI-Analyse und Embeddings |

Folge-Jobs übernehmen die Priorität des auslösenden Jobs. Für jedes Dokument und jeden Job-Typ gibt es höchstens einen offenen Job. Wird ein solcher Job erneut eingereiht, übernimmt er die höhere der beiden Prioritäten.

### Status, Versuche und Zeitlimits

| Job-Status (Code) | Anzeige (Badge) | Reiter in der Jobliste |
|---|---|---|
| `Pending` | Wartend | Wartend |
| `Running` | Laufend | Laufend |
| `Succeeded` | Erfolgreich | Erfolgreich |
| `Failed` | Fehlgeschlagen | Fehlgeschlagen |
| `Cancelled` | Abgebrochen | Abgebrochen |

| Job-Typ (Code) | Anzeige | Max. Versuche | Zeitlimit |
|---|---|---|---|
| `ScanSource` | Quelle scannen | 1 | 6 Stunden |
| `Import` | Import | 3 | 10 Minuten |
| `Extract` | Text & OCR | 3 | mindestens 45 Minuten; steigt mit dem OCR-Zeitlimit |
| `Thumbnail` | Vorschaubild | 3 | 3 Minuten |
| `Classify` | KI-Analyse | 4 | mindestens 15 Minuten; steigt mit dem Zeitlimit je Modellanfrage und Bildseiten |
| `Embed` | Embeddings | 4 | mindestens 20 Minuten; steigt mit dem Zeitlimit je Modellanfrage |

- **Wiederholung:** Nach einem vorübergehenden Fehler wartet der Job 30 Sekunden × 4^(Versuch − 1), höchstens 2 Stunden (30 s, 2 min, 8 min …). Dauerhafte Fehler wie verschlüsselte oder beschädigte Dateien werden nicht wiederholt. Ist der letzte Versuch verbraucht oder der Fehler dauerhaft, gilt der Job als fehlgeschlagen. Bei „Text/OCR“ erhält das Dokument dann den Status „Fehler“ mit der Fehlermeldung. Bei KI-Analyse und Embeddings wird nur der KI- bzw. Embedding-Status auf Fehler gesetzt (z. B. „KI-Fehler“).
- **Verschieben:** In folgenden Fällen wird ein Job verschoben, ohne dass ein Versuch zählt:
  - Datei wird noch geschrieben;
  - Quelle offline (15 Minuten);
  - Ollama nicht erreichbar (2 Minuten);
  - Worker wird beendet (5 Sekunden).

  Die Jobliste zeigt dann „Nächster Versuch um …“.

Die Zeitlimits skalieren mit den relevanten Einstellungen, damit ein größeres Anfrage-Zeitlimit nicht dazu führt, dass
der Job vorher abgebrochen wird: Text & OCR erhält mindestens 45 Minuten und zusätzlich das OCR-Zeitlimit je Dokument
plus 15 Minuten; Klassifizierung mindestens 15 Minuten oder (3 + Zahl der für Bildtranskription genutzten Seiten)
mal das Anfrage-Zeitlimit; Embeddings mindestens 20 Minuten oder das Doppelte des Anfrage-Zeitlimits. Ein Timeout
einer Modellanfrage zählt als Fehlversuch, wenn Ollama nach einer kurzen Statusprüfung erreichbar ist. Ist Ollama nicht
erreichbar, wird der Job ohne Fehlversuch verschoben. Bei sehr großen Scans (ungefähr über 500 Seiten) kann trotzdem
das Joblimit vor dem Ende greifen.

### Leases, Absturz und Neustart

- Ein laufender Job hält eine **Lease** von 2 Minuten. Der Worker verlängert sie alle 15 Sekunden per Heartbeat und erfährt dabei auch von Abbruchwünschen.
- **Geordneter Stopp** (`docker compose stop`, Wartezeit 45 Sekunden): Laufende Jobs werden ohne Fehlversuch zurückgegeben und beim nächsten Start fortgesetzt.
- **Absturz:** Die Wartung prüft jede Minute auf abgelaufene Leases und gibt betroffene Jobs nach 5 Sekunden wieder frei („Verarbeitung unterbrochen (Worker beendet oder nicht mehr erreichbar)“). Dieser Versuch zählt. Ist die Höchstzahl erreicht, erhält das Dokument die Meldung „Verarbeitung wiederholt abgebrochen – bitte erneut starten.“
- **Neustart:** Ein neu gestarteter Worker mit gleichem Namen (`Worker__Name`, Standard `worker`) übernimmt die Jobs seines Vorgängers sofort, sofern kein Worker dieses Namens mehr aktiv ist.

### Steuern: Pausieren, Abbrechen, Wiederholen, Neu verarbeiten

| Aktion | Wo | Rolle | Wirkung |
|---|---|---|---|
| „Pausieren“ / „Fortsetzen“ | Seite „Verarbeitung“ | Administrator | Keine Spur holt neue Jobs ab; laufende Jobs werden noch beendet. Neue Dateien und Uploads werden weiterhin eingereiht und nach dem Fortsetzen verarbeitet |
| Abbrechen (einzelner Job) | „Laufende Jobs“, Jobliste | Benutzer, Administrator | Wartende Jobs sofort; laufende Jobs beim nächsten Heartbeat. Das Dokument bleibt im bisherigen Zustand |
| „Wartende abbrechen“ | „Verarbeitungsspuren“, je Spur | Administrator | Bricht alle wartenden Jobs der Spur ab |
| „Erneut versuchen“ | Jobliste | Benutzer, Administrator | Stellt einen fehlgeschlagenen oder abgebrochenen Job mit zurückgesetzten Versuchen neu ein |
| „Fehlgeschlagene wiederholen“ | Seite „Verarbeitung“ | Benutzer, Administrator | Dasselbe für alle fehlgeschlagenen und abgebrochenen Jobs |

**Neu verarbeiten:** Im Dokumentdetail finden Sie die Aktionen unter „Weitere Aktionen“. In der Dokumentliste wählen Sie für mehrere Dokumente „Neu verarbeiten …“. Alle Jobs laufen mit Priorität „Manuell“:

| Detailseite | Mehrfachauswahl | Ausgelöster Job |
|---|---|---|
| „Komplett neu verarbeiten“ | „Alles“ | Text/OCR neu (abgeleitete PDFs und Vorschaubild werden verworfen), danach Vorschaubild, KI-Analyse und Embeddings |
| „OCR wiederholen“ | „OCR + Text“ | Wie oben, zusätzlich mit OCR aller Seiten (sofern OCR aktiv ist und nicht auf „Nie“ steht) |
| „KI-Auswertung wiederholen“ | „KI-Auswertung“ | Nur KI-Analyse |
| „Semantik-Index erneuern“ | „Semantik-Index“ | Nur Embeddings |
| „Vorschaubild erneuern“ | „Vorschaubild“ | Nur Vorschaubild |

### Schritte und Pipeline-Version

Jeder Verarbeitungsschritt wird je Dokument in der Tabelle `document_steps` protokolliert, mit Status, Dauer, Engine und Pipeline-Version ([`StepTracker.cs`](../src/Dms.Infrastructure/Processing/StepTracker.cs), [`PipelineVersions.cs`](../src/Dms.Infrastructure/Processing/PipelineVersions.cs)). Die Schritte heißen „Import“, „Textextraktion“, „OCR“, „Suchindex“, „Vorschaubild“, „KI-Analyse“ und „Embeddings“; ihr Status lautet „Ausstehend“, „Läuft“, „OK“, „Fehler“ oder „Übersprungen“. Sie sehen sie im Dokumentdetail im Reiter „Verlauf“ unter „Verarbeitungsschritte“.

Ein Schritt gilt als aktuell, wenn er erfolgreich war und mit der aktuellen Pipeline-Version lief (derzeit `3` für „Textextraktion“, `2` für „OCR“, sonst `1`). Ein erneut eingereihter Job „Text/OCR“ ohne „Neu verarbeiten“ prüft den Suchindex und plant gegebenenfalls nur noch fehlende Folge-Jobs ein. Die Wartung holt Dokumente nach einer Änderung der Textqualitätsprüfung gezielt nach (siehe „Seitenqualität“).

## Live-Monitoring

Die Seite **Verarbeitung** (`/Processing`, Überschrift „Verarbeitung & Monitoring“) steht allen angemeldeten Benutzern zur Verfügung. Sie zeigt:

- **Kopfbereich:** Ein Verbindungs-Badge zeigt den Zustand an: „Live“, „Abfrage“, wenn ein Proxy die Live-Verbindung puffert, „Verbinde neu …“, „Pausiert“, wenn der Tab länger als eine Minute im Hintergrund liegt, „Getrennt“ oder „Abgemeldet“, wenn die Sitzung abgelaufen ist. Daneben stehen „Fehlgeschlagene wiederholen“ (nur sichtbar, wenn es fehlgeschlagene Jobs gibt) und „Pausieren“/„Fortsetzen“. Hinweise erscheinen bei pausierter Verarbeitung, bei nicht erreichbarem Ollama und wenn kein Worker innerhalb von 30 Sekunden einen Status gemeldet hat („Kein Worker aktiv.“).
- **Kennzahlen:** Gesamtfortschritt, Warteschlange, Durchsatz (Jobs pro Minute) und geschätzte Restzeit, beide auf Basis der letzten 15 Minuten.
- **„Verarbeitungsschritte“:** Fortschritt von Text & OCR, KI-Analyse und semantischer Erschließung.
- **„Laufende Jobs“:** Fortschritt, Laufzeit, Link zum Protokoll des Jobs und Abbrechen.
- **„Verarbeitungsspuren“:** Je Spur die Anzahl wartender, laufender und fehlgeschlagener Jobs, der Durchsatz pro Minute, die durchschnittliche Dauer und die Restzeit.
- **„System“:** Die Kennzahlen jedes Workers:
  - CPU und Load, RAM bzw. Container-RAM;
  - Speicherbelegung von Daten, Originalen, Quellen und temporären Dateien;
  - GPU über `nvidia-smi` und die geladenen KI-Modelle;
  - verfügbare Werkzeuge: OCRmyPDF, Tesseract mit Sprachen, LibreOffice, Poppler und Drehungserkennung.
- **„KI (Ollama)“:** Server, Text-, Bild- und Embedding-Modell sowie der Anteil semantisch erschlossener Dokumente.
- **„Jobs“:** Reiter je Status, Filter je Spur, 50 Einträge pro Seite, mit Versuchen, Dauer, nächstem Versuch und letzter Fehlermeldung.

Der Worker veröffentlicht seine Kennzahlen alle 5 Sekunden in der Tabelle `worker_status` ([`MetricsPublisher.cs`](../src/Dms.Worker/Services/MetricsPublisher.cs)). Gleichzeitig schreibt er eine Heartbeat-Datei im Container. Der Docker-Healthcheck des Workers prüft, ob diese Datei jünger als 2 Minuten ist.

### Live-Protokoll

Der Abschnitt „Live-Protokoll“ zeigt die Protokollzeilen von Web-Anwendung und Worker in Echtzeit ([`processing.js`](../src/Dms.Web/wwwroot/js/processing.js)). Er steht nur den Rollen „Benutzer“ und „Administrator“ zur Verfügung, nicht der Rolle „Leser“.

**Filter:**

- **Stufe:** „Alle Stufen“, „Info und höher“ (Standard), „Warnungen und Fehler“ oder „Nur Fehler“.
- **Quelle:** „Web“ oder „Worker“.
- **Freitextsuche** „Im Protokoll suchen“ in Nachricht und Kategorie; <kbd>Esc</kbd> leert das Feld.
- **Dokument oder Job:** Der Link „Protokoll zu diesem Dokument anzeigen“ im Dokumentdetail (`/Processing?documentId=…`) und der Protokoll-Button eines laufenden Jobs (`?jobId=…`) setzen diesen Filter.

Stufe und Quelle merkt sich der Browser.

**Schaltflächen:**

- **Auto-Scroll:** ein- und ausschalten mit <kbd>Leertaste</kbd> im Protokoll; <kbd>Ende</kbd> springt ans Ende.
- **„Ältere“:** lädt 500 weitere Zeilen.
- **Kopieren:** kopiert die sichtbaren Zeilen.
- **Download:** lädt das gefilterte Protokoll als `homedms-log-yyyyMMdd-HHmmss.log` herunter, höchstens 50.000 Zeilen.
- **Leeren:** leert die Anzeige.

Die Anzeige behält höchstens 5000 Zeilen, ohne Auto-Scroll bis zu 20.000. Ausnahmen lassen sich je Zeile aufklappen. Tastenkürzel auf der Seite: <kbd>l</kbd> springt zum Live-Protokoll, <kbd>r</kbd> aktualisiert die Jobliste.

**Technik:**

- Die Seite empfängt Status und Protokoll per Server-Sent Events über `/api/monitor/stream?topics=status,logs`. Der Server sendet alle 20 Sekunden ein Lebenszeichen und Status-Schnappschüsse alle 3 Sekunden, nach Änderungen schon nach 1 Sekunde.
- Nach einer Unterbrechung liefert er bis zu 1000 verpasste Zeilen nach.
- Bleiben Statusmeldungen 15 Sekunden aus, fragt die Seite `/api/monitor/status` direkt ab. Neue Verbindungsversuche erfolgen mit wachsendem Abstand von 3 bis 60 Sekunden.
- Die Protokollzeilen landen in der Tabelle `processing_events` ([`DbLoggerProvider.cs`](../src/Dms.Infrastructure/Logging/DbLoggerProvider.cs)). HomeDMS-Kategorien (`Dms.*`), Werkzeugausgaben (`tool:*`) und Lifecycle-Meldungen werden ab „Information“ gespeichert. Andere Kategorien werden ab „Warnung“, Datenbankbibliotheken nur bei Fehlern gespeichert. Der Filter „Werkzeuge“ zeigt `tool:*`-Kategorien; die Quelle bleibt „Worker“.

## Speicherlayout und Aufbewahrung

Alle Verzeichnisse liegen standardmäßig unter `/data` (`Storage:DataRoot`; in Docker der Host-Ordner `DMS_DATA_DIR`, Standard `./data`). Jedes Verzeichnis lässt sich über `Storage:<Name>Path` einzeln umlegen ([`FileStore.cs`](../src/Dms.Infrastructure/Storage/FileStore.cs)).

| Verzeichnis | Schlüssel | Inhalt |
|---|---|---|
| `sources/` | `Storage:SourcesPath` | Standardwurzel für Archivquellen; in Docker stattdessen `/sources`, schreibgeschützt |
| `inbox/` | `Storage:InboxPath` | Ordner der Systemquelle „Eingang“ |
| `originals/` | `Storage:OriginalsPath` | Verwaltete Kopien: `{erste 2 Zeichen des SHA-256}/{SHA-256}{Endung}`. **Unersetzlich – sichern.** |
| `processed/` | `Storage:ProcessedPath` | Verarbeitete Eingangsdateien: `{yyyy-MM}/{relativer Pfad}` |
| `quarantine/` | `Storage:QuarantinePath` | Abgelehnte Eingangsdateien: `{yyyy-MM}/{relativer Pfad}`. Prüfen Sie diese Dateien und spielen Sie sie erneut ein oder löschen Sie sie |
| `derived/` | `Storage:DerivedPath` | `{xx}/{Dokument-ID}/ocr.pdf` (durchsuchbares PDF) und `preview.pdf` (PDF-Fassung) |
| `thumbnails/` | `Storage:ThumbnailsPath` | `{xx}/{Dokument-ID}.png` |
| `exports/` | `Storage:ExportsPath` | Erzeugte Exportpakete |
| `temp/` | `Storage:TempPath` | Arbeitsdateien (`upload-*`, `extract-*`, `thumb-*`) |

`{xx}` steht für die letzten beiden Hex-Zeichen der Dokument-ID. Das durchsuchbare PDF und die PDF-Fassung können Sie im Dokumentdetail über das Menü „Datei“ herunterladen („Durchsuchbares PDF“, „PDF-Fassung“). `derived/` und `thumbnails/` lassen sich durch Neuverarbeitung wiederherstellen; dabei läuft die OCR allerdings erneut. Hinweise zur Sicherung finden Sie in [Backup und Wiederherstellung](11-backup-and-restore.md).

Die **Wartung** des Workers ([`MaintenanceService.cs`](../src/Dms.Worker/Services/MaintenanceService.cs)) räumt stündlich auf, erstmals 5 Minuten nach dem Start. Die Fristen stellen Sie unter **Einstellungen → „Aufbewahrung von Protokollen“** ein:

| Daten | Einstellung | Standard |
|---|---|---|
| Erfolgreiche und abgebrochene Jobs | „Abgeschlossene Jobs“ (`Retention:FinishedJobsDays`) | 14 Tage |
| Fehlgeschlagene Jobs | dreifache Frist der abgeschlossenen Jobs | 42 Tage |
| Protokollzeilen (`processing_events`) | „Verarbeitungsprotokoll“ (`Retention:ProcessingEventsDays`) | 30 Tage |
| Änderungsprotokoll (`audit_events`) | „Änderungsprotokoll (Audit)“ (`Retention:AuditEventsDays`, mindestens 30) | 730 Tage |
| Veraltete Worker-Einträge (`worker_status`) | fest | 1 Tag |
| Temporäre Dateien in `temp/` | fest | 24 Stunden |

## Relevante Einstellungen

Diese Werte ändern Sie unter **Einstellungen → Allgemein** in den Abschnitten „Texterkennung (OCR)“ und „Verarbeitung & Import“. Die Standardwerte stammen aus der Konfiguration (z. B. Umgebungsvariable `Ocr__Languages`); in der Datenbank werden nur Abweichungen gespeichert. Web-Anwendung und Worker übernehmen Änderungen nach wenigen Sekunden ohne Neustart ([`DmsSettings.cs`](../src/Dms.Infrastructure/Settings/DmsSettings.cs), [`SettingsService.cs`](../src/Dms.Infrastructure/Settings/SettingsService.cs), siehe auch [Konfiguration](05-configuration.md)).

| Einstellung (Oberfläche) | Schlüssel | Standard | Bereich | Bedeutung |
|---|---|---|---|---|
| „OCR aktiv“ | `Ocr:Enabled` | an | – | OCR grundsätzlich ein/aus |
| „Wann OCR ausführen?“ | `Ocr:Mode` | `Auto` | `Auto`, `Always`, `Never` | Siehe [Wann OCR läuft](#wann-ocr-läuft) |
| „Sprachen“ | `Ocr:Languages` | `deu+eng` | – | Tesseract-Sprachen, verbunden mit `+` |
| „Schräglage korrigieren“ | `Ocr:Deskew` | an | – | `--deskew` |
| „Seiten automatisch drehen“ | `Ocr:RotatePages` | an | – | `--rotate-pages` (benötigt OSD) |
| „Threads je OCR-Vorgang“ | `Ocr:ThreadsPerJob` | 0 (automatisch) | 0–64 | Threads je OCR-Lauf |
| „Zeitlimit je Dokument“ | `Ocr:TimeoutSeconds` | 900 s | 60–14400 | Zeitlimit eines OCRmyPDF-Laufs, mindestens 30 s je zu erkennender Seite; der Job endet spätestens nach 45 Minuten |
| „Zeitlimit je Seite“ | `Ocr:PageTimeoutSeconds` | 180 s | 10–3600 | Tesseract-Zeitlimit je Seite |
| „Seiten überspringen ab“ | `Ocr:SkipBigMegapixels` | 150 MP | 10–2000 | Größere Seiten erkennt OCRmyPDF nicht |
| „Parallele Import-/Datei-Jobs“ | `Processing:IoConcurrency` | 2 | 1–16 | Spur `Io` |
| „Parallele OCR-Jobs“ | `Processing:OcrConcurrency` | 2 | 1–16 | Spur `Ocr` |
| „Parallele KI-Jobs“ | `Processing:AiConcurrency` | 1 | 1–8 | Spur `Ai` |
| „Maximale Dateigröße“ | `Processing:MaxFileSizeMb` | 250 MB | 1–4096 | Gilt für Scan, Import und Upload |
| „Standard-Scanintervall neuer Quellen“ | `Processing:DefaultScanIntervalMinutes` | 60 min | 0–10080 | Vorgabe im Quellen-Editor |
| „Wartezeit für neue Dateien“ | `Processing:FileStabilitySeconds` | 5 s | 1–600 | Mindestalter einer Datei vor dem Import |
| „Vorschaubilder erzeugen“ | `Processing:GenerateThumbnails` | an | – | Vorschaubild-Jobs |
| „Office-Dokumente für die Vorschau in PDF umwandeln“ | `Processing:ConvertOfficeToPdf` | an | – | PDF-Fassung über LibreOffice für DOCX, XLSX, PPTX, ODT, ODS, ODP |

Pausieren und Fortsetzen speichern den Schalter `Processing:Paused`. Größe und Überlappung der Such-Chunks (`Search:ChunkSize` 1200, `Search:ChunkOverlap` 200) sowie die KI-Schalter beschreiben [Sucharchitektur](08-search-architecture.md) und [Lokale KI und Ollama](09-local-ai-and-ollama.md). Lösungen für typische Probleme, etwa fehlende Sprachpakete oder Offline-Quellen, finden Sie unter [Fehlerbehebung](12-troubleshooting.md).
