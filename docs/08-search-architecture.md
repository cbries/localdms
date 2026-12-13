# 8 Suche

## Überblick

HomeDMS hat ein einziges Suchfeld für Suchbegriffe und Phrasen, Nummern wie IBAN oder Rechnungsnummer, Beträge,
Datumsangaben, Filter wie `jahr:2024` und Umschreibungen in eigenen Worten. Für jede Anfrage führt HomeDMS bis zu fünf
Teilsuchen in PostgreSQL aus und fasst sie zu einer Rangliste zusammen:

- **Volltext** über den Text jeder Seite (deutsche Stammformen, unabhängig von Akzenten),
- **Titel/Metadaten** über Titel, Dateiname, Absender, Typ, Kategorie, Tags, Notizen und Ablagepfade,
- **Kennungen** wie IBAN, Rechnungsnummer, Betrag oder Datum, unabhängig von Leerzeichen und Bindestrichen,
- **Ähnliche Schreibweise** für Tipp- und OCR-Fehler über ein Suchlexikon,
- **Bedeutung** (semantische Suche) über Embeddings eines lokalen Ollama-Modells mit `pgvector`.

Die ersten vier Teilsuchen kommen ohne KI aus; ist Ollama nicht erreichbar oder die KI ausgeschaltet, entfällt nur die
Bedeutungssuche. Jeder Treffer zeigt, über welche Teilsuche er gefunden wurde, dazu Textausschnitte mit Seitenzahl und
Links direkt zur Fundstelle im Dokument.

```text
Suchfeld ──► /Documents?q=…&mode=…&sort=…   (Razor-Seite, serverseitig)
               │
               ▼
     SearchQueryParser: Phrasen, -Ausschluss, OR, Präfix*, Filter (jahr:, typ:, …)
               │
               ├──► SearchFilter: Suchsyntax + Filterleiste (Papierkorb immer ausgeschlossen)
               │
               ├──► Anfrage-Embedding über Ollama (startet sofort, läuft parallel, mit Zeitlimit) ──┐
               ▼                                                                                  │
     Teilsuche                Datenquelle                    Gewicht   Badge                      │
       Volltext Seiten        document_pages.search_vector   1,0       „Volltext“                 │
       Titel/Metadaten        documents.search_vector        1,0       „Titel/Metadaten“          │
       Kennungen              document_identifiers           1,5       „Kennung“                  │
       Fehlertoleranz         search_terms + pg_trgm         0,5       „Ähnliche Schreibweise“    │
       Bedeutung              document_embeddings (HNSW)     0,8       „Bedeutung“   ◄────────────┘
               │
               ▼
     Reciprocal Rank Fusion: Punkte = Σ Gewicht / (60 + Rang)
               │
               ▼
     Ausschlüsse (-wort) entfernen ─► sortieren ─► Seite ausschneiden
               │
               ▼
     Textausschnitte (ts_headline), beste Seite, Facetten ─► Trefferliste
```

| Baustein | Quelle | Aufgabe |
|---|---|---|
| Parser | [`SearchQueryParser.cs`](../src/Dms.Core/Search/SearchQueryParser.cs) | zerlegt die Eingabe in Begriffe, Alternativen und Filter |
| tsquery | [`TsQueryBuilder.cs`](../src/Dms.Core/Search/TsQueryBuilder.cs) | erzeugt einen immer gültigen `to_tsquery`-Ausdruck |
| Filter | [`SearchFilter.cs`](../src/Dms.Infrastructure/Search/SearchFilter.cs) | SQL-Bedingungen aus Suchsyntax und Filterleiste |
| Suche | [`SearchService.cs`](../src/Dms.Infrastructure/Search/SearchService.cs) | Teilsuchen, Fusion, Sortierung, Ausschnitte, Facetten |
| Indexierung | [`DocumentIndexer.cs`](../src/Dms.Infrastructure/Processing/DocumentIndexer.cs) | Seiten, Abschnitte (Chunks), Kennungen, Suchlexikon, Dokumentvektor |
| Kennungen | [`IdentifierExtractor.cs`](../src/Dms.Core/Text/IdentifierExtractor.cs) | erkennt IBAN, Nummern, Beträge, Datumsangaben |
| Embeddings | [`EmbeddingService.cs`](../src/Dms.Infrastructure/Ai/EmbeddingService.cs) | Modellregistrierung, Vektoren, HNSW-Indizes |
| Oberfläche | [`Index.cshtml`](../src/Dms.Web/Pages/Documents/Index.cshtml), [`Index.cshtml.cs`](../src/Dms.Web/Pages/Documents/Index.cshtml.cs) | Suchseite `/Documents` |

Suchfelder gibt es in der Kopfzeile (Tastenkürzel `/`), auf der Seite „Start“ und über der Dokumentliste
(Tastenkürzel `s`). Alle führen zu `/Documents?q=…`; die Suche läuft serverseitig in der Razor-Seite, eine eigene
JSON-Such-API gibt es nicht. Dokumente im Papierkorb werden nie gefunden.

Auffindbar ist ein Dokument, sobald Textextraktion und Indexierung abgeschlossen sind (Status „Durchsuchbar“), also
schon bevor KI-Auswertung und Embeddings fertig sind; siehe [Dokumentverarbeitung](06-document-processing.md).

## 8.1 Suchmodi

Neben dem Suchfeld wählen Sie den Suchmodus:

| Modus | URL-Parameter | Volltext, Titel/Metadaten | Kennungen | Ähnliche Schreibweise | Bedeutung |
|---|---|---|---|---|---|
| „Intelligent“ (Standard) | `mode` leer | ja | ja | ja, wenn „Fehlertolerante Suche“ aktiv ist | ja, wenn die Bedingungen unten erfüllt sind |
| „Exakt“ | `mode=Exact` | ja | ja | nein | nein |
| „Nach Bedeutung“ | `mode=Semantic` | nur als Ersatz* | nur als Ersatz* | nur als Ersatz* | ja |

\* Ist die Bedeutungssuche nicht möglich (Bedingungen unten nicht erfüllt oder kein Anfrage-Embedding), sucht auch
„Nach Bedeutung“ klassisch wie „Intelligent“, statt eine leere Liste zu zeigen.

„Exakt“ und „Nach Bedeutung“ erscheinen zusätzlich als Filter-Chips „Nur exakte Treffer“ bzw. „Nur Bedeutungssuche“;
ein Klick darauf schaltet zurück auf „Intelligent“.

Die Bedeutungssuche läuft nur, wenn alle folgenden Bedingungen erfüllt sind:

1. Der Modus ist nicht „Exakt“.
2. „KI-Funktionen aktiv“ und „Semantische Suche“ sind eingeschaltet.
3. Der freie Suchtext ist mindestens 3 Zeichen lang. Filter und Ausschlüsse zählen nicht mit.
4. Mindestens ein positives Suchwort enthält einen Buchstaben. Reine Zahlenfolgen wie `2024 0815` lösen also nie eine
   Bedeutungssuche aus.
5. Ein Embedding-Modell ist verfügbar und liefert den Vektor innerhalb der „Wartezeit auf semantische Suche“.

Das Anfrage-Embedding startet vor den Datenbankabfragen und läuft parallel zu ihnen. Fällt es aus, erscheint über der
Trefferliste einer dieser Hinweise:

| Situation | Hinweis |
|---|---|
| Ollama nicht erreichbar, kein Embedding-Modell oder falsche Vektordimension | „Semantische Suche derzeit nicht verfügbar (Ollama oder Embedding-Modell fehlt) – es wird klassisch gesucht.“ |
| Zeitlimit überschritten | „Semantische Suche hat zu lange gedauert (Modell wird evtl. gerade geladen) – es wird klassisch gesucht.“ |
| Modus „Nach Bedeutung“, aber Bedingung 2, 3 oder 4 nicht erfüllt | „Semantische Suche ist deaktiviert oder die Anfrage ist zu kurz – es wird klassisch gesucht.“ |

Im Modus „Nach Bedeutung“ laufen die klassischen Teilsuchen (Volltext, Titel/Metadaten, Kennungen, ähnliche
Schreibweise) nur in diesen Fällen, dann aber vollständig – der Hinweis „es wird klassisch gesucht“ trifft also immer zu
([`SearchService.cs`](../src/Dms.Infrastructure/Search/SearchService.cs), Variable `classic`). Hat die
Bedeutungssuche zum Ergebnis beigetragen, lautet die Kopfzeile „N Dokumente (X ms · inkl. Bedeutungssuche)“.

## 8.2 Abfragesyntax

| Eingabe | Bedeutung | Beispiel |
|---|---|---|
| mehrere Wörter | alle Wörter müssen vorkommen (UND) | `heizung wartung` |
| `"…"` oder `„…“` | Phrase: die Wörter stehen direkt hintereinander | `"heizung wartung"` |
| `-wort`, `-"…"` | Ausschluss eines Worts, einer Kennung, eines Betrags, Datums oder einer Phrase | `Musterstadt -Strom`, `Rechnung -"Stadtwerke Musterstadt"`, `Rechnung -RE-2024-0815` |
| `OR`, `ODER`, `\|` | Alternative zum vorherigen Begriff | `strom OR gas` |
| `wort*` | Präfix (Wortanfang) | `versich*` |
| `schlüssel:wert` | Filter, siehe unten | `jahr:2024 typ:rechnung` |

Regeln des [Parsers](../src/Dms.Core/Search/SearchQueryParser.cs):

- `OR` und `ODER` wirken nur großgeschrieben und als eigenes Wort; ein kleingeschriebenes „oder“ ist ein normales
  Suchwort. Ein `OR` am Anfang wird ignoriert, ein Ausschluss wird nie zur Alternative.
- Eine Phrase beginnt mit `"`, `„`, `“` oder `”` und endet mit `"`, `“` oder `”`; fehlt das schließende Zeichen, endet
  sie mit der Eingabe. Ein `-` direkt vor dem öffnenden Anführungszeichen schließt die ganze Phrase aus
  (`-"Stadtwerke Musterstadt"`, auch `-„…“`). Innerhalb einer Phrase sind `-` und `*` normale Zeichen; `*` wirkt außerdem
  nur bei einem einzelnen Wort.
- Alle Zeichen außer Buchstaben und Ziffern trennen Wörter; Groß- und Kleinschreibung spielen keine Rolle. Eingaben
  wie `Max-Mustermann`, `AB/123` oder `RE-2024-0815` werden deshalb als Phrase gesucht, unbekannte Schlüssel wie
  `foo:bar` als Phrase „foo bar“.
- Besteht die Eingabe nur aus Ausschlüssen (z. B. `-strom`), wird nicht gesucht. Die Liste zeigt dann alle Dokumente,
  die zu den Filtern passen; der Ausschluss wird ignoriert.
- Die Suchseite kürzt die Eingabe auf 500 Zeichen. Der Parser verarbeitet höchstens 32 Begriffe und kürzt Wörter auf
  64 Zeichen.

Der [`TsQueryBuilder`](../src/Dms.Core/Search/TsQueryBuilder.cs) übersetzt die Eingabe in einen Ausdruck für
`to_tsquery` (nicht `websearch_to_tsquery`). Jedes Wort besteht nur aus Buchstaben und Ziffern und steht in
Hochkommas, eine Operator-Injektion ist damit ausgeschlossen. Ein Beispiel aus den Unit-Tests:

```text
Eingabe:  "heizung wartung" versich* -angebot strom OR gas
tsquery:  ('heizung' <-> 'wartung') & 'versich':* & !'angebot' & ('strom' | 'gas')
```

### Filter in der Suchsyntax

| Schlüssel | Alternativen | Wirkung | Beispiel |
|---|---|---|---|
| `jahr:` | `year:` | Dokumentdatum im angegebenen Jahr; ein Bereich setzt „Von“ und „Bis“ | `jahr:2024`, `jahr:2022-2024` |
| `typ:` | `type:` | Dokumenttyp | `typ:rechnung` |
| `kategorie:` | `category:` | Kategorie | `kategorie:"Energie und Versorgung"` |
| `tag:` | – | Tag | `tag:handwerker` |
| `von:` | `from:`, `korrespondent:` | Absender, dessen Name den Wert enthält | `von:telekom` |
| `format:` | – | Gruppe von Dateiformaten | `format:pdf`, `format:office` |
| `status:` | – | Verarbeitungs- oder Prüfstatus | `status:pruefen` |
| `steuer:` | – | Steuerrelevanz oder Steuerkategorie | `steuer:ja` |

Die Filter verhalten sich so ([`SearchFilter.cs`](../src/Dms.Infrastructure/Search/SearchFilter.cs)):

- **Allgemein:** Schlüssel unterscheiden nicht zwischen Groß- und Kleinschreibung. Werte mit Leerzeichen setzen Sie in
  gerade Anführungszeichen direkt nach dem Doppelpunkt. Je Schlüssel gilt die letzte Angabe; Filter aus der Suchsyntax
  ergänzen die Filterleiste.
- **`jahr:`** gilt für Jahre von 1901 bis 2199; ungültige Angaben werden ignoriert. Ein Bereich überschreibt die
  Datumsfelder der Filterleiste.
- **Namensvergleich** (`typ:`, `kategorie:`, `tag:`, `von:`): Verglichen werden normalisierte Namen, also
  kleingeschrieben, Umlaute als ae/oe/ue/ss, ohne Akzente, ohne Rechtsformzusätze wie „GmbH“, „KG“, „e. V.“ oder
  „& Co“, ohne das Wort „und“ und nur aus Buchstaben und Ziffern.
  - `typ:` und `kategorie:` vergleichen mit Schlüssel und Name des Katalogeintrags. Zuerst wird exakt gesucht; gibt es
    keinen exakten Treffer, genügt es, dass Schlüssel oder Name mit dem Wert beginnen oder der Name ihn enthält.
    Mehrere passende Einträge werden ODER-verknüpft. Passt keiner, ist das Ergebnis leer; der Filter wird nicht
    stillschweigend ignoriert.
  - `von:` verlangt, dass der Absendername den Wert enthält. `von:müller` findet daher auch „Mueller GmbH“.
  - `tag:` verlangt exakte Übereinstimmung. Das Dokument muss alle Tags aus Filterleiste und Suchsyntax tragen.
- **`format:`** kennt `pdf`, `bild` (auch `foto`, `jpg`, `png`, `tif` …), `word`/`docx`, `excel`/`xlsx`/`tabelle`,
  `powerpoint`/`pptx`, `mail`/`eml`/`msg`, `text`/`txt`/`md`, `html` und `office`. Ein unbekannter Wert ergibt ein
  leeres Ergebnis, sofern in der Filterleiste kein Format gewählt ist.
- **`status:`** kennt `prüfen`/`pruefen`/`ungeprueft` (Prüfung nötig), `geprüft`, `fehler`, `ausstehend`,
  `verarbeitung`, `fertig` und `durchsuchbar`, jeweils auch englisch (z. B. `review`, `failed`). Unbekannte Werte
  werden ignoriert.
- **`steuer:`** akzeptiert `ja` oder `nein` (auch `true`/`false`, `1`/`0`, `relevant`) oder den Namen einer
  Steuerkategorie. Eine unbekannte Kategorie ergibt ein leeres Ergebnis.

## 8.3 Die Teilsuchen im Detail

### 8.3.1 Volltext und Titel/Metadaten

**Textsuchkonfiguration.** `dms_german` ist eine Kopie von `pg_catalog.german` (Snowball-Stammformen, deutsche
Stoppwörter). Für die Token-Typen `word`, `hword` und `hword_part` ist zusätzlich `unaccent` vorgeschaltet. Laut
Kommentar in der [Migration](../src/Dms.Infrastructure/Data/Migrations/20261210174406_Initial.cs) gilt damit
„Müller = Muller“.

**Seitenebene.** `document_pages.search_vector` ist eine generierte Spalte
(`to_tsvector('dms_german', coalesce(text, ''))`, `STORED`), die PostgreSQL automatisch aktuell hält. Gespeichert wird
der bereinigte Seitentext.

**Dokumentebene.** `documents.search_vector` setzt sich aus drei gewichteten Teilen zusammen:

| Gewicht | Felder |
|---|---|
| A | Titel, Dateiname (`_`, `.`, `-` als Leerzeichen), Absender |
| B | Dokumenttyp, Kategorie, Zusammenfassung, Empfänger, Tags |
| C | Notizen, Metadatenwerte unter 200 Zeichen, relative Ablagepfade (`_`, `.`, `/`, `-` als Leerzeichen) |

Dieser Vektor ist keine generierte Spalte. Der `DocumentIndexer` aktualisiert ihn per SQL bei jeder Indexierung, nach
Bearbeitung oder KI-Klassifizierung und nach dem Umbenennen von Katalogeinträgen (dann stapelweise je 500 Dokumente).

**Bewertung.** Beide Teilsuchen ordnen mit `ts_rank_cd`; im Dokumentvektor zählen dabei die Gewichte A > B > C. Bei der
Seitensuche zählt je Dokument die beste Seite, die Anzahl passender Seiten erscheint als „N Seiten mit Treffern“.
Intern werden höchstens 5000 passende Seiten betrachtet; daraus entstehen höchstens 200 Dokumente.

**Zusammengeschriebene Wörter.** Ein Wort wie „Gasheizung“ bleibt im Volltext ein einziges Wort; die Suche nach
„heizung“ trifft es dort nicht. Hier setzt die Fehlertoleranz an (8.3.3).

### 8.3.2 Kennungen

Beim Indexieren erkennt der [`IdentifierExtractor`](../src/Dms.Core/Text/IdentifierExtractor.cs) Kennungen auf jeder
Seite. Gespeichert werden höchstens 400 je Seite und 2000 je Dokument in `document_identifiers`, jeweils mit
Seitenzahl. Beschriftete Nummern müssen normalisiert 3–40 Zeichen lang sein und eine Ziffer enthalten.

| Art (`kind`) | Erkennung | Vergleichswert |
|---|---|---|
| `Iban` | IBAN-Muster plus Prüfziffer (Modulo 97); typische OCR-Lesefehler werden sicherheitsbegrenzt korrigiert (siehe unten) | normalisiert |
| `InvoiceNumber` | nach „Rechnungsnummer“, „Rechnung Nr“, „Belegnummer“, „Rg.-Nr“, „Invoice number“ … | normalisiert |
| `ContractNumber` | nach „Vertragsnummer“, „Versicherungsscheinnummer“, „Policennummer“ … | normalisiert |
| `CustomerNumber` | nach „Kundennummer“, „Kd.-Nr“, „Mitgliedsnummer“, „Kontonummer“ … | normalisiert |
| `TaxNumber` | nach „Steuernummer“, „St.-Nr“, „Steuer-ID“, „USt-IdNr“ … | normalisiert |
| `Amount` | Geldbeträge ungleich 0 | Betrag ohne Vorzeichen, Format `0.00` |
| `Date` | Datumsangaben | `yyyy-MM-dd` |
| `Code` | sonstige Zeichenfolgen mit 5–40 Zeichen und mindestens 3 Ziffern; reine Ziffernfolgen mit genau 5 oder 8 Stellen (Postleitzahlen, Datumsziffern) zählen nicht | normalisiert |
| `Email` | E-Mail-Adressen | kleingeschrieben |

„Normalisiert“ heißt: nur Buchstaben und Ziffern, in Großbuchstaben. Aus `RE-2024-0815` wird also `RE20240815`.

**OCR-tolerante IBAN.** Bei gescannten Belegen liest die Texterkennung gelegentlich Buchstaben statt Ziffern, etwa
`DEO2` statt `DE02`. Besteht ein IBAN-Kandidat die Prüfziffer nicht, versucht
[`IdentifierExtractor.RepairIban`](../src/Dms.Core/Text/IdentifierExtractor.cs) eine Korrektur – aber nur an Stellen,
an denen ausschließlich Ziffern stehen dürfen: an den beiden Prüfziffern und bei Ländern mit rein numerischer
Kontonummer (u. a. DE, AT, ES, PL) im ganzen Kontoteil. Ersetzt werden nur die typischen Verwechslungen O/Q/D → 0,
I/L → 1, Z → 2, S → 5, G → 6 und B → 8, höchstens 2 Zeichen je IBAN, und das Ergebnis muss die Prüfziffer bestehen.
Gespeichert wird die korrigierte Form; der Seitentext bleibt unverändert. Erfunden wird nichts: Eine IBAN mit falscher
Prüfziffer, mit mehr als 2 Lesefehlern oder mit einem Buchstaben im (alphanumerischen) Kontoteil etwa einer britischen
IBAN bleibt unerkannt. Gemessen am Beispiel eines eingescannten Zahnarztbelegs: OCR las „IBAN DEO2 1203 0000 0000
2020 51“, gespeichert und gefunden wird `DE02 1203 0000 0000 2020 51`.

Auf der Anfrageseite entfernt HomeDMS Filterangaben und Anführungszeichen und sucht dann:

- die **ganze Eingabe**, wenn sie normalisiert mindestens 5 Zeichen und eine Ziffer hat, exakt und als „enthält“,
- **Beträge** (`1.234,56`, `12,50`, `12.50`, `100€`, `12,50€`) als normalisierten Betrag,
- **Datumsangaben** (`15.03.2024`, `15.3.24`, `2024-03-15`, `15/03/2024`) als ISO-Datum; zweistellige Jahre bis 49
  gelten als 20xx,
- **E-Mail-Adressen** (`kassenwart@tv-musterstadt.example`) exakt in Kleinbuchstaben,
- alle **übrigen Wörter** (durch Leerzeichen getrennt) mit mindestens 4 Zeichen und einer Ziffer exakt, ab 5 Zeichen
  auch als „enthält“.

Beträge und Datumsangaben treffen nur exakt und nur Kennungen derselben Art. Ein exakter Nummerntreffer zählt mehr als
ein „enthält“-, Betrags- oder Datumstreffer; bei gleicher Bewertung entscheidet die früheste Seite.

Aus den Integrationstests: Jede der folgenden Eingaben findet dieselbe Rechnung mit dem Badge „Kennung“, auch im Modus
„Exakt“.

```text
RE-2024-0815                   re 2024 0815
DE89370400440532013000         DE89 3704 0044 0532 0130 00
238,00                         238,00 €
```

### 8.3.3 Fehlertoleranz und „Meinten Sie“

Diese Teilsuche läuft nur im Modus „Intelligent“ und nur, wenn „Fehlertolerante Suche“ eingeschaltet ist.

1. **Suchlexikon.** Beim Indexieren landen die Wörter des Seitentextes kleingeschrieben in `search_terms`, höchstens
   6000 je Dokument. Aufgenommen werden Wörter mit 3–48 Zeichen, die überwiegend aus Buchstaben bestehen (mindestens
   3 Buchstaben und mindestens zwei Drittel Buchstaben). `document_count` zählt, in wie vielen Dokumenten ein Wort
   vorkommt.
2. **Erweiterung.** Berücksichtigt werden höchstens 8 Suchwörter; Phrasen sind ausgenommen, und jedes Wort braucht
   mindestens 4 Zeichen mit mindestens 3 Buchstaben. Für jedes dieser Wörter sucht `pg_trgm` bis zu 8 ähnliche
   Lexikonbegriffe, sortiert nach Ähnlichkeit und Häufigkeit. Zwei Kriterien sind möglich:
   - `similarity` mit der Schwelle „Ähnlichkeitsschwelle Fehlertoleranz“,
   - `word_similarity` (Operator `<%`): Das Suchwort steckt in einem längeren Begriff, etwa in einer
     Wortzusammensetzung. Hierfür setzt HomeDMS `pg_trgm.word_similarity_threshold` auf die Schwelle plus 0,15
     (beim Standard 0,45 also 0,6), damit eine strengere Einstellung auch Wortteile strenger prüft.

   Beide Werte gelten nur für die laufende Transaktion (`set_config(…, true)`) und werden auf 0,1–0,95 begrenzt
   ([`SearchService.FuzzyThresholds`](../src/Dms.Infrastructure/Search/SearchService.cs)).
3. **Fehlertolerante Abfrage.** Jedes Wort ab 3 Zeichen wird zum Präfix und mit den gefundenen Begriffen ODER-verknüpft,
   z. B. `('gasheitzung':* | 'gasheizung' | …)`. Diese Teilsuche findet deshalb auch Wörter, die mit dem Suchwort
   beginnen.
4. **Treffer.** Gesucht wird damit in Seiten und Dokumentvektor. Hinzu kommt die Trigramm-Ähnlichkeit des Suchtextes zu
   Titel und Dateiname, die nur mit Faktor 0,2 eingeht. Die Treffer erhalten das Badge „Ähnliche Schreibweise“ und das
   Gewicht 0,5.
5. **„Meinten Sie: …?“** Der Vorschlag erscheint, wenn Volltext und Titel/Metadaten zusammen weniger als 3 Dokumente
   gefunden haben und mindestens ein Suchwort nicht im Lexikon steht. Jedes unbekannte Wort wird durch den
   ähnlichsten Lexikonbegriff ersetzt; ein Klick auf den Vorschlag startet die neue Suche.

Ist die Fehlertoleranz aktiv, werden auch die Textausschnitte mit der erweiterten Abfrage erzeugt; korrigierte Wörter
sind damit ebenfalls markiert. Aus den Integrationstests: `Gasheitzung` findet das passende Dokument mit „Ähnliche
Schreibweise“ und zeigt „Meinten Sie: gasheizung?“.

### 8.3.4 Bedeutung (semantische Suche)

**Vorbereitung beim Import.** Details dazu stehen in [Dokumentverarbeitung](06-document-processing.md).

OCR-Seiten mit einer Tesseract-Confidence unter 50 bleiben im Dokumenttext erhalten, werden aber aus Volltext-,
Kennungs- und Chunk-/Embedding-Index ausgeschlossen. Seiten ohne Confidence-Messung (z. B. aus OCRmyPDF) bleiben
indexiert und lassen sich im Dokumentdetail mit Tesseract gezielt nachbewerten. Nach einer Änderung der Chunk-Logik
werden veraltete Abschnitte bei der nächsten Synchronisierung neu aufgebaut; bis dahin berücksichtigt die semantische
Suche nur Abschnitte mit dem aktuellen Chunking-Schlüssel.

1. **Abschnitte.** Beim Indexieren wird der Text in Abschnitte (Chunks) zerlegt, bevorzugt an Absatz-, Satz- oder
   Wortgrenzen. Jeder Abschnitt kennt seine Seiten (`page_from`, `page_to`). Größe und Überlappung kommen aus den
   Einstellungen (Standard 1200 und 200 Zeichen). Wirksam ist eine Größe von 300–4000 Zeichen und eine Überlappung
   bis zur halben Größe.
2. **Embeddings.** Der Embed-Job berechnet über Ollama (`/api/embed`, je 16 Abschnitte) einen Vektor je Abschnitt,
   mit modellspezifischem Dokumentpräfix. Die Vektoren landen in `document_embeddings`; die Spalte `embedding` vom Typ
   `vector` hat keine feste Dimension, `model_id` ordnet sie dem Modell zu. Haben sich Abschnittsgröße oder Überlappung
   geändert, zerlegt der Job das Dokument vorher neu.
3. **Index je Modell.** Für jedes Modell wird zur Laufzeit ein partieller HNSW-Index `ix_document_embeddings_hnsw_m{id}`
   angelegt, mit Kosinus-Operatoren und `WHERE model_id = {id}`:
   - bis 2000 Dimensionen auf `embedding::vector(N)` (Operatorklasse `vector_cosine_ops`),
   - bis 4000 Dimensionen auf `halfvec(N)` (`halfvec_cosine_ops`),
   - darüber ohne Index; dann wird exakt gesucht.

**Anfrage.**

1. Die Anfrage wird mit dem Anfragepräfix des Modells eingebettet (siehe Tabelle unten).
2. PostgreSQL bestimmt die 120 nächsten Abschnitte des aktiven Modells nach Kosinus-Ähnlichkeit
   (`1 - (embedding <=> anfrage)`), unter Beachtung aller Filter. Dafür gilt `SET LOCAL hnsw.ef_search = 240`; ab
   pgvector 0.8 zusätzlich `hnsw.iterative_scan = relaxed_order`, damit auch gefilterte Abfragen genügend Treffer
   liefern.
3. Ein Abschnitt zählt nur, wenn seine Ähnlichkeit mindestens
   `max(Mindestähnlichkeit, beste Ähnlichkeit − 0,15)` beträgt (siehe 8.9).
4. Je Dokument zählt der beste Abschnitt, höchstens 200 Dokumente; Badge „Bedeutung“, Gewicht 0,8. Gibt es keinen
   Volltext-Ausschnitt, zeigt der Treffer den Abschnittstext (bis 260 Zeichen) mit Link auf `page_from`.

| Modellname enthält | Dokumentpräfix | Anfragepräfix |
|---|---|---|
| `nomic-embed` | `search_document: ` | `search_query: ` |
| `e5` | `passage: ` | `query: ` |
| `mxbai-embed`, `snowflake-arctic-embed` | – | `Represent this sentence for searching relevant passages: ` |
| `embeddinggemma` | `title: none \| text: ` | `task: search result \| query: ` |
| `qwen3-embedding` | – | `Instruct: …` plus Zeilenumbruch und `Query: ` |
| andere, z. B. `bge-m3` | – | – |

**Modellwechsel.** Das Embedding-Modell legen Sie unter „Einstellungen“ → „KI-Modelle“ → „Modellauswahl“ in der Zeile
„Embeddings“ fest. Beim ersten Einsatz eines Modells registriert HomeDMS es, ermittelt die Dimension über einen
Testaufruf, legt den HNSW-Index an und setzt das Modell sofort aktiv. Dokumente ohne Embeddings des neuen Modells
fehlen in der Bedeutungssuche, bis die Neuberechnung im Hintergrund fertig ist. Den Stand zeigt die Modellseite als
„Aktuell: X von Y Dokumenten eingebettet (Modell).“

Die Neuberechnung stoßen diese Wege an:

- die Worker-Wartung „Embeddings abgleichen“, 2 Minuten nach dem Start und danach alle 10 Minuten,
- „Einstellungen“ → „System & Wartung“ → „Semantische Suche abgleichen“ → „Jetzt abgleichen“,
- „Semantik-Index erneuern“ auf der Detailseite eines Dokuments,
- „Neu verarbeiten …“ → „Semantik-Index“ für eine Auswahl in der Liste.

Die beiden Abgleiche wirken nur, wenn „KI-Funktionen aktiv“, „Semantische Suche“ und „Embeddings automatisch erzeugen“
eingeschaltet sind und Ollama erreichbar ist. Sie reihen je Lauf bis zu 5000 Dokumente ein, deren Abschnitte veraltet
sind (auch nach geänderter Abschnittsgröße) oder denen Embeddings des aktiven Modells fehlen. Embeddings und Indizes
früherer Modelle bleiben in der Datenbank erhalten.

## 8.4 Zusammenführung der Treffer (Reciprocal Rank Fusion)

Die Rohwerte der Teilsuchen (`ts_rank_cd`, Kosinus-Ähnlichkeit, Kennungsbewertung) lassen sich nicht miteinander
vergleichen. Sie bestimmen deshalb nur die Reihenfolge innerhalb ihrer Liste. Danach erhält jedes Dokument für jede
Liste, in der es auf Rang r steht, `Gewicht / (60 + r)` Punkte. Die Punkte werden addiert (`RrfK = 60`).

| Teilsuche | Badge | Gewicht | Kandidaten |
|---|---|---|---|
| Volltext (Seiten) | „Volltext“ | 1,0 | bis 200 Dokumente (aus höchstens 5000 Seiten) |
| Titel/Metadaten | „Titel/Metadaten“ | 1,0 | bis 200 |
| Kennungen | „Kennung“ | 1,5 | bis 200 |
| Fehlertoleranz | „Ähnliche Schreibweise“ | 0,5 | bis 200 |
| Bedeutung | „Bedeutung“ | 0,8 | bester Abschnitt je Dokument aus 120 Abschnitten |

Rechenbeispiele: Rang 1 in „Volltext“ und in „Titel/Metadaten“ ergibt 1/61 + 1/61 ≈ 0,0328; Rang 1 in „Volltext“ und
Rang 3 in „Bedeutung“ ergibt 1/61 + 0,8/63 ≈ 0,0291; nur Rang 1 in „Kennung“ ergibt 1,5/61 ≈ 0,0246. Dokumente, die
mehrere Teilsuchen finden, stehen also oben. Ein Kennungstreffer schlägt einen einzelnen Volltexttreffer auf gleichem
Rang. Bedeutungstreffer ergänzen die Liste, verdrängen Dokumente mit den gesuchten Wörtern aber selten.

**Ausschlüsse.** Nach der Fusion entfernt HomeDMS jeden Kandidaten, den der ausgeschlossene Begriff selbst exakt
finden würde – und nur diesen ([`SearchService.ExcludedAsync`](../src/Dms.Infrastructure/Search/SearchService.cs)):

- im Volltext von Dokumentvektor oder einer Seite als Wort, Phrase oder Präfix (`TsQueryBuilder.BuildAny`, die
  Ausschlüsse sind ODER-verknüpft), ergänzt um `phraseto_tsquery` mit dem Rohtext des Begriffs – damit greifen auch
  Codes wie `SW-2024-031877`, E-Mail-Adressen und Datumsangaben genau so, wie der Index sie zerlegt hat;
- als dieselbe Kennung (nur der ganze Begriff, exakt normalisiert, z. B. IBAN mit oder ohne Leerzeichen), derselbe
  Betrag (`-238,00`) oder dasselbe Datum (`-05.03.2024`) in jeder Schreibweise
  ([`IdentifierQuery.ForExclusion`](../src/Dms.Core/Search/IdentifierQuery.cs)).

Nie wird über Teilwörter, ähnliche Schreibweise oder Bedeutung ausgeschlossen: `-SW-2024-031877` entfernt nicht alle
Dokumente mit „2024“, `-kassenwart@tv-musterstadt.example` nicht alle mit „Musterstadt“. Der Ausschluss gilt auch für
Bedeutungstreffer. Aus den Integrationstests (`ExclusionsRemoveExactlyWhatTheTermFinds`): Von Rechnung und Stromvertrag der „Stadtwerke
Musterstadt“ lässt `Musterstadt -Strom` nur die Rechnung übrig, `Musterstadt -RE-2024-0815`,
`Musterstadt -238,00` und `Musterstadt -05.03.2024` lassen nur den Stromvertrag übrig.

**Trefferzahl.** Die angezeigte Zahl zählt die verbleibenden Kandidaten aller Teilsuchen. Da jede Teilsuche höchstens
200 Dokumente liefert, ist sie bei sehr allgemeinen Begriffen nach oben begrenzt.

## 8.5 Sortierung und Blättern

Zur Auswahl stehen „Relevanz“ (ohne Suchbegriff als „Neueste zuerst“ beschriftet), „Dokumentdatum ↓“,
„Dokumentdatum ↑“, „Zuletzt importiert“ und „Titel A–Z“.

- **Mit Suchbegriff** sortiert und blättert HomeDMS im Speicher über alle fusionierten Kandidaten. „Relevanz“ ordnet
  nach Punkten, bei Gleichstand nach Dokumentdatum. Bei Datumssortierung stehen Dokumente ohne Datum am Ende; bei
  Gleichstand entscheiden die Punkte.
- **Ohne Suchbegriff** (leeres Feld oder nur Filter) blättert die Datenbank direkt, standardmäßig nach dem neuesten
  Dokumentdatum, danach nach dem Importdatum. Als Ausschnitt dient die Zusammenfassung.
- Die **Seitengröße** kommt aus „Treffer je Seite“ (Standard 25) oder dem URL-Parameter `size` (1–100); `page` reicht
  bis 10 000.

## 8.6 Trefferdarstellung

**Ausschnitte.** Je Dokument erzeugt `ts_headline` Ausschnitte für die bis zu 3 besten Seiten (nach `ts_rank_cd`, dann
Seitenzahl), jeweils höchstens 2 Fragmente mit 12–32 Wörtern, getrennt durch „ … “. Der Text wird zuerst HTML-kodiert,
erst danach werden die eigenen Markierungen durch `<mark>` ersetzt; Dokumenttext kann so kein HTML einschleusen.
Fehlt ein Volltext-Ausschnitt, zeigt der Treffer den gefundenen Kennungswert („Kennung“ mit markiertem Wert) und/oder
den Abschnitt der Bedeutungssuche (ohne Markierung), jeweils mit Seitenlink. Gibt es beides nicht, erscheint die
Zusammenfassung.

**Listenansicht.** Die „Listenansicht“ zeigt je Treffer:

- bis zu 2 Ausschnitte, jeweils mit Link „S. n“ auf `/Documents/{id}?q=…&page=n`,
- die Badges der Teilsuchen: „Volltext“ blau, „Titel/Metadaten“ lila, „Kennung“ grün, „Bedeutung“ gelb,
  „Ähnliche Schreibweise“ grau,
- bei mehr als einer Fundseite „N Seiten mit Treffern“.

Der Titel verlinkt auf die beste Seite: die des ersten Ausschnitts, sonst die der Kennung, sonst die des
Bedeutungsabschnitts. Die „Kachelansicht“ zeigt nur Vorschaubild, Titel, Datum, Absender und Typ. Die gewählte Ansicht
merkt sich der Browser (`localStorage`, Schlüssel `dms-documents-view`).

**Detailseite.** Die PDF-Ansicht (PDF.js) springt auf die Seite aus `page`, trägt die Suchbegriffe in das Feld
„Im Dokument suchen“ ein und markiert alle Fundstellen ohne Rücksicht auf Groß-/Kleinschreibung und Akzente. Mit
„Vorheriger Treffer“ und „Nächster Treffer“ wechseln Sie zwischen ihnen; das Tastenkürzel `s` setzt den Fokus in das
Feld. Der Reiter „Text“ markiert die Begriffe und scrollt zum Abschnitt der Seite (ab Seite 2) bzw. zur ersten
Markierung.

Die Begriffe ermittelt der Browser aus `q` ([`pdfviewer.js`](../src/Dms.Web/wwwroot/js/pdfviewer.js)). Phrasen in
geraden oder deutschen Anführungszeichen bleiben zusammen. Ausschlüsse (`-wort`, `-"…"`), Filter samt Wert (`jahr:2024`,
`kategorie:"Haus & Garten"`), einbuchstabige Wörter sowie „und“, „oder“, „and“, „or“, „not“, „der“, „die“ und „das“ entfallen. Markiert
werden die Wörter so, wie sie eingegeben wurden; Treffer über Stammformen, Fehlertoleranz oder Bedeutung sind im
Viewer daher nicht immer hervorgehoben.

## 8.7 Filter, Facetten und gespeicherte Suchen

**Filterleiste.** Der Bereich „Filter“ zeigt Facetten mit Anzahlen über die gesamte Treffermenge, nicht nur über die
aktuelle Seite: „Dokumenttyp“ und „Kategorie“ (je bis 20 Einträge), „Jahr“ (bis 30, neueste zuerst) und „Tags“
(bis 15). Sichtbar sind je Facette 8 Einträge, der Rest über „Mehr anzeigen (n)“. „Weitere Filter“ bietet „Von“ und
„Bis“, „Absender enthält …“, Steuer, Prüfstatus, Verarbeitung, Format und Quelle sowie die Schaltfläche
„Filter anwenden“.

„zurücksetzen“ entfernt alle Filter, Suchmodus und Sortierung; der Suchbegriff bleibt. Aktive Filter erscheinen als
Chips über den Treffern und lassen sich per Klick entfernen. Alle Filter wirken als SQL-Bedingung in jeder Teilsuche,
auch in der Vektorsuche.

**URL-Parameter.** Suche und Darstellung steuern `q`, `mode`, `sort`, `page` und `size`. Die Filter heißen `year`,
`from`, `to`, `type`, `category`, `tag`, `correspondentId`, `correspondent`, `format`, `status`, `review`,
`tax` (`1`/`0`), `taxcat` und `source`. Achtung: `from` und `to` sind Datumsangaben, in der Suchsyntax bedeutet `from:`
dagegen den Absender.

**Gespeicherte Suchen.** Das Lesezeichen-Symbol „Suche speichern“ öffnet einen Dialog mit Name (höchstens
100 Zeichen) und dem vorausgewählten Häkchen „Auf der Übersicht anzeigen“. Gespeichert werden je Benutzer alle
URL-Parameter außer `page` (höchstens 2000 Zeichen) über `POST /api/searches`; gelöscht wird über
`DELETE /api/searches/{id}`. Das Menü „Gespeicherte Suchen“ an der Dokumentliste zeigt bis zu 100 Einträge. Mit
gesetztem Häkchen erscheint die Suche zusätzlich auf der Seite „Start“ (Karte „Gespeicherte Suchen“, bis zu 12). Das
Ergebnis wird bei jedem Aufruf neu berechnet.

**„Inhaltlich ähnlich“.** Auf der Detailseite unter „Verknüpfte Dokumente“ dient der Mittelwert der Abschnittsvektoren
eines Dokuments als Anfrage an den HNSW-Index
([`SimilarDocuments.cs`](../src/Dms.Infrastructure/Search/SimilarDocuments.cs)). Angezeigt werden bis zu 6 Dokumente
ab 35 % Ähnlichkeit („NN % ähnlich“). Ein neues Embedding wird dafür nicht berechnet; „KI-Funktionen aktiv“ und
„Semantische Suche“ müssen aber eingeschaltet sein.

## 8.8 Betrieb ohne KI

| Situation | Verhalten |
|---|---|
| „KI-Funktionen aktiv“ oder „Semantische Suche“ ausgeschaltet | keine Bedeutungssuche und kein Hinweis (außer im Modus „Nach Bedeutung“); alle anderen Teilsuchen unverändert |
| Ollama nicht erreichbar oder Embedding-Modell fehlt | Hinweis „… derzeit nicht verfügbar …“; die klassischen Teilsuchen liefern das Ergebnis |
| Modell wird geladen oder Ollama ist ausgelastet | nach der „Wartezeit auf semantische Suche“ Hinweis „… hat zu lange gedauert …“ |
| Modus „Nach Bedeutung“, Bedeutungssuche nicht möglich | leere Trefferliste mit Hinweis; wechseln Sie auf „Intelligent“ |
| neue Dokumente ohne Embeddings | werden klassisch gefunden, über ihre Bedeutung erst nach dem Embed-Schritt |

Alle Ollama-Anfragen eines Prozesses teilen sich eine Warteschlange („Gleichzeitige Anfragen“ im Abschnitt
„Ollama-Verbindung“, Standard 1). Streamt der Assistent im Webprozess gerade eine Antwort, wartet das
Anfrage-Embedding der Suche. Nach Ablauf der Wartezeit erscheint dann der Hinweis „… hat zu lange gedauert …“.

Der **Assistent** sucht seine Quellen mit einem eigenen Verfahren
([`AssistantService.cs`](../src/Dms.Infrastructure/Ai/AssistantService.cs)):

- **lexikalisch** über Abschnitte: Wörter ab 3 Zeichen werden ODER-verknüpft, ab 5 Zeichen als Präfix, höchstens
  16 Wörter;
- **semantisch** mit 20 s Zeitlimit und der Schwelle `max(0,3, beste Ähnlichkeit − 0,3)`, die weiter gefasst ist als
  in der Trefferliste;
- **Fusion** ebenfalls per Reciprocal Rank Fusion mit k = 60, höchstens 3 Abschnitte je Dokument.

Mehr dazu in [Lokale KI und Ollama](09-local-ai-and-ollama.md).

## 8.9 Kalibrierung der semantischen Schwelle

Messungen mit `bge-m3` auf dem CPU-Testrechner (Kosinus-Ähnlichkeit):

| Messung | Ähnlichkeit |
|---|---|
| passende Umschreibungen (Rang 1 fast immer korrekt) | 0,44–0,67 |
| fachfremde Dokumente | 0,30–0,42 |

Daraus ergeben sich zwei Grenzen:

- **Untergrenze 0,40** als Standard für „Mindestähnlichkeit semantischer Treffer“ (40 %). Der frühere Wert 0,5
  verwarf 4 von 8 Umschreibungen.
- **Relatives Band 0,15:** Treffer dürfen höchstens 0,15 unter dem besten Treffer liegen, damit ein sehr guter Treffer
  kein Rauschen mitzieht. Das Band ist eine Konstante im Code (`SemanticRelativeBand`) und nicht einstellbar.

Zusammenspiel beider Grenzen:

| Bester Abschnitt | wirksame Schwelle | Folge |
|---|---|---|
| 0,62 | max(0,40; 0,47) = 0,47 | nur Treffer ab 0,47 |
| 0,48 | max(0,40; 0,33) = 0,40 | Treffer ab 0,40 |
| 0,38 | 0,40 | keine Bedeutungstreffer |

Beispiele, die im Test funktioniert haben:

| Anfrage | Ergebnis |
|---|---|
| „Wände streichen lassen“ | Dokument des Malerbetriebs auf Rang 1 |
| „Pflege der Grünanlage“ | Gartenbau-Dokument |
| „Mieterhöhung“ | Wohnbau-Dokument |
| „Urlaub Flugticket“ | 0 Treffer (richtig, es gibt kein solches Dokument) |

Ein Integrationstest prüft den Ablauf mit einem nachgebildeten Ollama, das Heizung/Therme und Wartung/Inspektion als
Synonyme behandelt: „Inspektion der Therme“ findet die Heizungsrechnung nur über „Bedeutung“, im Modus „Exakt“ gibt
es 0 Treffer.

So kalibrieren Sie die Schwelle für ein anderes Embedding-Modell:

1. Wählen Sie den Suchmodus „Nach Bedeutung“.
2. Suchen Sie nach Umschreibungen mehrerer bekannter Dokumente, also mit Wörtern, die im Dokument nicht vorkommen.
   Suchen Sie außerdem nach Themen, zu denen es sicher kein Dokument gibt.
3. Fehlen erwartete Dokumente, senken Sie „Mindestähnlichkeit semantischer Treffer“ in kleinen Schritten. Erscheinen
   fachfremde Dokumente, erhöhen Sie den Wert.
4. Die Ähnlichkeitswerte selbst zeigt die Trefferliste nicht an. Beurteilen Sie deshalb die Trefferlisten.

Die Skalen unterscheiden sich von Modell zu Modell. Prüfen Sie die Schwelle deshalb nach jedem Wechsel des
Embedding-Modells, und zwar erst, wenn die Neuberechnung abgeschlossen ist.

## 8.10 Indizes und Leistung

| Index | Spalte | Typ | Zweck |
|---|---|---|---|
| `ix_document_pages_search_vector` | `document_pages.search_vector` | GIN | Volltext je Seite |
| `ix_documents_search_vector` | `documents.search_vector` | GIN | Titel/Metadaten, Ausschlüsse |
| `ix_search_terms_term_trgm` | `search_terms.term` | GIN `gin_trgm_ops` | Fehlertoleranz |
| `ix_documents_title_trgm`, `ix_documents_original_file_name_trgm` | `documents.title`, `documents.original_file_name` | GIN `gin_trgm_ops` | Trigramm-Indizes auf Titel und Dateiname |
| `ix_correspondents_name_trgm` | `correspondents.name` | GIN `gin_trgm_ops` | Trigramm-Index auf dem Absendernamen (der Filter `von:` nutzt `name_key`) |
| `ix_document_identifiers_normalized_value` | `document_identifiers.normalized_value` | B-Baum | exakte Kennungen |
| `ix_document_identifiers_normalized_value_trgm` | `document_identifiers.normalized_value` | GIN `gin_trgm_ops` | fehlertolerante Kennungssuche |
| `ix_document_identifiers_document_id` | `document_identifiers.document_id` | B-Baum | Kennungen je Dokument |
| `ix_document_pages_document_id_page_number` | `document_pages (document_id, page_number)` | B-Baum | Seiten je Dokument |
| `ix_document_chunks_document_id_chunk_index` | `document_chunks (document_id, chunk_index)` | B-Baum | Abschnitte je Dokument |
| `ix_document_embeddings_document_model`, `ix_document_embeddings_model` | `document_embeddings` | B-Baum | Embeddings je Dokument und Modell |
| `ix_document_embeddings_hnsw_m{id}` | `document_embeddings.embedding` (partiell je Modell) | HNSW | Bedeutungssuche, zur Laufzeit angelegt |

Benötigte Erweiterungen sind `pg_trgm`, `unaccent` und `vector`; das Schema beschreibt
[Datenbankschema](07-database-schema.md).

Gemessene Werte auf dem CPU-Testrechner (16 CPUs, 62 GiB RAM, ohne GPU):

- **Suche:** 80–160 ms. Die Kopfzeile der Treffer zeigt die Dauer jeder Suche.
- **Erste semantische Anfrage:** etwa 2,2 s, weil Ollama das Embedding-Modell lädt. Das liegt innerhalb der
  Standard-Wartezeit von 6 s. „Modell im Speicher halten“ (Standard `5m`) gilt auch für Embedding-Anfragen; danach
  lädt Ollama das Modell bei der nächsten Anfrage erneut.
- **Embeddings mit `bge-m3`:** 0,1–0,6 s je Dokument.

Die Teilsuchen laufen nacheinander auf einer Datenbankverbindung in einer Transaktion. Parallel dazu läuft nur das
Anfrage-Embedding. Fusion, Sortierung und Blättern erfolgen im Speicher über höchstens 1000 Kandidaten (fünf Listen
mit je höchstens 200 Dokumenten).
Hinweise zur Optimierung stehen in [Leistung](13-performance.md), Fehlerbilder in
[Fehlerbehebung](12-troubleshooting.md).

## 8.11 Einstellungen

Die Sucheinstellungen finden Sie unter „Einstellungen“ → „Allgemein“ im Abschnitt „Suche“. Änderungen wirken ohne
Neustart für Web und Worker (Zwischenspeicher höchstens 5 s). Standardwerte lassen sich über die Schlüssel `Search:…`
vorgeben, siehe [Konfiguration](05-configuration.md).

| Eigenschaft | Standard | Bezeichnung in der Oberfläche | Bereich (UI) | Wirkung |
|---|---|---|---|---|
| `SemanticEnabled` | `true` | „Semantische Suche“ | – | Bedeutungssuche ein/aus |
| `FuzzyEnabled` | `true` | „Fehlertolerante Suche“ | – | Teilsuche „Ähnliche Schreibweise“ und „Meinten Sie“ |
| `FuzzyThreshold` | `0.45` | „Ähnlichkeitsschwelle Fehlertoleranz“ | 10–90 % | `pg_trgm.similarity_threshold`; `word_similarity_threshold` liegt 0,15 höher (beim Standard 0,6). |
| `PageSize` | `25` | „Treffer je Seite“ | 10–100 | Seitengröße der Trefferliste |
| `ChunkSize` | `1200` | „Abschnittsgröße“ | 300–4000 Zeichen | Textabschnitte ohne vorangestellten Titel |
| `ChunkOverlap` | `200` | „Überlappung“ | 0–2000 Zeichen | höchstens die halbe Abschnittsgröße |
| `SemanticMinSimilarity` | `0.4` | „Mindestähnlichkeit semantischer Treffer“ | 0–100 % | Untergrenze der Bedeutungssuche (8.9) |
| `SemanticTimeoutSeconds` | `6` | „Wartezeit auf semantische Suche“ | 1–60 Sekunden | Dauert die Bedeutungssuche länger, erscheinen nur Treffer aus Volltext, Titel/Metadaten, Kennungen und Fehlertoleranz. |

Ändern Sie Abschnittsgröße oder Überlappung, zerlegt HomeDMS alle Dokumente im Hintergrund neu und bettet sie neu ein.
Die Oberfläche lehnt eine Überlappung über der halben Abschnittsgröße ab („Die Überlappung darf höchstens die Hälfte
der Abschnittsgröße betragen.“).

Weitere Einstellungen mit Einfluss auf die Suche sind „KI-Funktionen aktiv“ und „Embeddings automatisch erzeugen“
(Abschnitt „KI-Funktionen“), „Gleichzeitige Anfragen“ und „Modell im Speicher halten“ (Abschnitt „Ollama-Verbindung“)
sowie das Embedding-Modell unter „Einstellungen“ → „KI-Modelle“.

Eine Anleitung für Endanwender enthält das [Benutzerhandbuch](14-user-guide.md).
