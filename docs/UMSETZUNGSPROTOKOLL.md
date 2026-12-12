# Umsetzungsprotokoll

## Ziel und Rahmen

Umgesetzt wurde LocalDMS als lokal betriebenes Dokumentenmanagementsystem für Privathaushalte mit Weboberfläche,
separatem Worker, PostgreSQL/pgvector und optionaler lokaler KI über Ollama. Änderungen und Artefakte dieser Umsetzung
liegen im Ordner `localDms`; das Referenzprojekt `analyseDocs` wurde nur gelesen.

## Annahmen

- Betrieb erfolgt im privaten Heimnetz bzw. lokal, nicht als öffentlich erreichbarer Internetdienst.
- Originale in Referenzquellen bleiben unangetastet; abgeleitete Dateien und verwaltete Kopien liegen im
  konfigurierten Datenverzeichnis.
- KI ist optional. Klassische Suche, Import und OCR sollen auch bei nicht verfügbarem Ollama nutzbar bleiben.
- Die Oberfläche und nutzergerichtete Dokumentation sind deutsch; die Anrede ist „Sie“.
- Ein Testsystem mit CPU und 16 CPUs / 62 GiB RAM diente zur Laufzeitmessung. GPU-Leistung wurde nicht bewertet.

## Wesentliche Entscheidungen

| Entscheidung | Begründung |
|---|---|
| Getrennte Projekte für Core, Infrastructure, Web und Worker | Fachlogik bleibt I/O-frei; Verarbeitung kann unabhängig von Web-Anfragen laufen. |
| PostgreSQL als persistente Job-Queue | Keine zusätzliche Queue-Infrastruktur; `SKIP LOCKED`, Leases, Heartbeats und NOTIFY unterstützen Parallelität und Wiederaufnahme. |
| Drei Worker-Lanes mit eigenen Grenzen | OCR, I/O und KI beanspruchen Ressourcen unterschiedlich; KI-Parallelität ist auf höchstens 8 begrenzt. |
| Gemeinsame Wertebereiche für Einstellungen | Wiederverwendbare Grenzwerte halten UI-Validierung und Laufzeitverarbeitung konsistent; ungültige Konfiguration wird nicht unbemerkt anders behandelt. |
| Quellen read-only, verwaltete Kopien getrennt | Schützt Archivoriginale und ermöglicht zugleich kontrollierte, atomare Ablage. |
| PostgreSQL-Volltext, pg_trgm, Kennungen und pgvector kombiniert | Klassische Suche bleibt ohne KI verfügbar; semantische Treffer ergänzen sie. |
| E-Mail-Adressen als Kennungen indexieren und exakt suchen | E-Mail-Adressen sind häufige Dokumentmerkmale und sollen nicht durch die Zerlegung in allgemeine Suchwörter unpräzise werden. |
| Trefferfusion per Reciprocal Rank Fusion mit gemeinsamem K | Die unterschiedlichen Rohscores werden nicht direkt miteinander verglichen. |
| Ein gemeinsamer Grenzwert für Assistenten-Dokumentauswahl | Oberfläche, Bulk-Aktion und API erhalten dasselbe Limit von 100 Dokumenten. |
| Trigrammindex für normalisierte Kennungen ergänzt | Die Kennungssuche verwendet denselben fehlertoleranten Indexmechanismus; Migration und Integrationstest sichern das ab. |
| `word_similarity_threshold` = Ähnlichkeitsschwelle + 0,15 | Wortteiltreffer werden etwas strenger als gewöhnliche Trigramm-Ähnlichkeit bewertet. |
| „Nach Bedeutung“ fällt bei fehlendem Embedding auf klassische Suche zurück | Nutzer erhalten Treffer statt einer überraschend leeren Ergebnisliste; ein Hinweis erklärt den Wechsel. |
| Ausschlüsse nach exakter Suchbedeutung | `-wort`, `-"Phrase"`, Kennungen, Beträge und Daten sollen genau das ausschließen, was der Begriff selbst findet, nicht zufällig Teilwörter oder Ähnlichkeitstreffer. |
| IBAN-OCR-Reparatur nur mit Positionsregeln, maximal zwei Korrekturen und Prüfsumme | Typische OCR-Verwechslungen werden aufgefangen, ohne beliebige Kontonummern zu erfinden. |
| Musterlisten trennen Zeilen, `;` oder `,`; Komma in Namen durch `*` ersetzen | Lesbare Konfiguration bei einem einfachen, dokumentierbaren Trennzeichen. |
| Modelle standardmäßig „Automatisch“ | Vorhandene Modelle werden anhand einer Präferenzliste gewählt; es wird kein Modell ohne Zustimmung geladen. |
| Modellidentität toleriert `:latest`; tatsächliche Modellwahl wird angezeigt | Ein beweglicher Tag soll nicht zu unnötigem Profil- oder Wechselalarm führen; Betreiber sehen, welches Modell wirklich antwortet. |
| Ersetztes Embedding-Modell anhand der Dimension erkennen | Ein inkompatibler alter Vektorbestand wird verworfen und kontrolliert neu aufgebaut, statt mit falscher Dimension weiterzusuchen. |
| KI in der Ersteinrichtung standardmäßig aktiviert | Jobs können warten, bis Ollama verfügbar ist, statt dass die spätere Verarbeitung durch einen vergessenen Schalter blockiert wird. |
| Werkzeugprotokolle ab Informationsebene in `processing_events` | OCR-/Office-Werkzeuge werden nachvollziehbar, ohne ein separates Logsystem einzuführen. |
| Keep-alive je Modellanfrage statt `OLLAMA_KEEP_ALIVE` in Compose | Die UI-Einstellung gilt für einzelne Aufrufe; parallele Ollama-Containerkonfiguration bleibt auf Parallelität und geladene Modelle beschränkt. |
| Einheitliche Jobnamen aus `JobRules.DisplayName` | Jobtyp, Badge und Liste verwenden dieselben Bezeichnungen, damit Statusbegriffe nicht auseinanderlaufen. |

## Korrekturen aus Verifikation

- Suchausschlüsse wurden an Phrasen, Bindestrichcodes und E-Mail-Adressen live geprüft. Ein vorheriger Fehler, der
  Teilstücke wie „2024“ oder „Musterstadt“ zu breit ausschloss, wurde korrigiert.
- Ein Scan las `DE02` als `DEO2`. Die IBAN wurde nach OCR-toleranter Korrektur mit gültiger Prüfsumme gespeichert,
  belegt und unter normalisierter Schreibweise gefunden.
- Ein Integrationstest für offline Quellen scheiterte zunächst, weil eine neu angelegte Testdatei wegen des
  Stabilitätsfensters noch nicht importiert wurde. Der Test setzt nun das Dateialter explizit.
- Modell-Zeitüberschreitungen unterscheiden jetzt zwischen erreichbar (Fehlversuch) und nicht erreichbar (Job wird
  ohne Fehlversuch verschoben), statt dauerhaft endlos zu wiederholen.
- Die E2E-Verifikation fand eine fehlende Trigramm-Indexmigration und korrigierte die Dokumentation zu Zeitlimits,
  Modellauflösung und UI-Grenzen.

## E2E- und Betriebsverifikation

Die ursprünglichen 18 Szenarien wurden über direkte Laufzeitprüfungen, Integrationstests und UI-/API-Checks abgedeckt.
Einige Fälle sind automatisiert, andere wurden live mit dem Compose-Testsystem geprüft.

| Szenarien | Verifikation |
|---|---|
| 1–6 | Ersteinrichtung, Administrator, Quelle, PDF-Import, OCR und Suche nach Betrag `127,62` |
| 7 | Suchtreffer-Link öffnet das Dokument auf der passenden Seite und übergibt die Suchanfrage |
| 8 | KI-Status aller Testdokumente abgeschlossen |
| 9 | Metadaten-API speichert Titel/Korrespondent und sperrt manuelle Felder gegen Überschreiben |
| 10–12 | Semantische Suche, Assistentenantwort und Dokument-/Seitenquelle im gestreamten Ergebnis |
| 13 | Verarbeitung pausiert; wartender Job verbraucht keine Versuche und wird nach Resume fortgesetzt |
| 14 | Neustart erhält Dokumente und Anmeldung; Healthcheck nach ca. 6 s erfolgreich |
| 15 | Ollama-Ausfall lässt KI-Jobs wartend; klassische Suche bleibt verfügbar und Jobs laufen nach Wiederkehr weiter |
| 16 | Offline-Quelle markiert Dateien nicht als fehlend; durch Integrationstest abgedeckt |
| 17 | Duplikaterkennung anhand des Inhalts-Hashes; Integrationstest und Laufzeitprüfung |
| 18 | Sicherung, In-place-Restore und Disaster-Recovery wurden ausgeführt und geprüft |

Direkt gemessene Zeiten: Sicherung ca. 2 s, In-place-Restore 13,7 s, Disaster-Recovery 43 s, Update 81 s. Zeiten hängen
von Hardware und Datenbestand ab.

## Qualität und Sicherheit

- Build: 0 Warnungen, 0 Fehler.
- Unit-Tests: 128/128 bestanden.
- Integrationstests: 42/42 bestanden (Testcontainers mit pgvector/pgvector:pg17).
- Formatprüfung: `dotnet format Dms.slnx --verify-no-changes --severity warn` sauber.
- npm audit: keine bekannten Schwachstellen im geprüften Stand.
- Trivy: keine HIGH-/CRITICAL-Schwachstellen in den geprüften Web- und Worker-Images.
- Webzugriff erfordert Anmeldung; Rollen, Antiforgery, Login-Limit und Lockout sind vorhanden. Container laufen mit
  reduzierten Rechten. Weitere Details: [Sicherheit](10-security.md).

## Bekannte Einschränkungen

- KI auf CPU kann pro Dokument Minuten benötigen; GPU im Container wurde nicht getestet.
- Pro Teilsuche werden höchstens 200 Dokumente berücksichtigt; insgesamt werden höchstens 1000 Kandidaten fusioniert.
- Das Suchlexikon `search_terms` wird derzeit nicht bereinigt; „Meinten Sie“ übernimmt Filter nicht in den Vorschlag.
- Quarantäne wird nur für Eingangsdateien beim Verschieben in `processed` verwendet; übergroße Dateien werden nur dort quarantänisiert.
- WebP/BMP/GIF verwenden Tesseract direkt und nicht OCRmyPDF. „OCR wiederholen“ kann auch bei ausgeschalteter OCR aufgerufen werden.
- Modell-Downloads haben kein Zeitlimit. Ersetzte Embedding-Modelle werden von einer Webinstanz verzögert erkannt.
- OCR-Scans mit mehr als ungefähr 500 Seiten können an der Jobgrenze scheitern; das OCR-Zeitlimit beeinflusst die Jobgrenze.
- Semantische Nachbarn können auch bei Kennungssuchen auftreten. Positive Volltextphrasen aus Bindestrichcodes mit Ziffern treffen gegebenenfalls nur über Kennungen.
- Kleine 3B-Modelle lassen im Assistenten mitunter Quellenmarker `[n]` weg oder vereinfachen mehrdeutige Fragen; die Quellenliste wird separat angezeigt.
- Bei einer OCR-korrigierten IBAN zeigt der PDF-Text weiterhin den OCR-Fehler; die Fundstelle wird nicht pixelgenau im PDF-Viewer markiert.
- Weitere dokumentierte Grenzen: Datenbank-Auswertungen des Assistenten werden schlüsselwortbasiert erkannt; `ContextWindow` wirkt nur bei Bildtranskription; der verarbeitete Eingangsordner verwendet den UTC-Monat.

## Dokumentation

Die vollständige Kapitelübersicht steht in der [README](../README.md). Eine praktische Betriebsanleitung ist unter
[Start und Nutzung](ANLEITUNG-START-UND-NUTZUNG.md) verfügbar.
