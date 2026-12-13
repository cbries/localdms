# Schlechte Scans: OCR-Qualität sichtbar machen und gezielt verbessern

Stand: 13. Dezember 2026 · HomeDMS / LocalDMS

## Kurzfassung

Nicht jede gescannte Seite liefert brauchbaren Text. HomeDMS macht diese Fälle jetzt sichtbar,
ermöglicht eine gezielte OCR-Prüfung und versucht bei schwachen Ergebnissen eine zusätzliche
Schräglagenkorrektur. OCR-Seiten mit gemessener Confidence unter 50 bleiben sichtbar, werden
aber nicht für Volltextsuche und Embeddings verwendet.

Ein stark schräg gescannter Kassenbon lieferte zuvor keinen Text. Nach der erweiterten Erkennung
wurden im konkreten Test 148 Wörter mit einer seitenweisen OCR-Confidence von 77,4 erkannt.
Das ist ein überprüftes Einzelbeispiel, keine allgemeine Erkennungsquote.

## Was hat sich geändert?

| Bereich | Bisheriges Problem | Aktuelles Verhalten |
|---|---|---|
| Texterkennung | Ein OCR-Lauf kann technisch erfolgreich sein, aber keinen brauchbaren Text liefern. | Schwache Ergebnisse werden zusätzlich geprüft und gegebenenfalls erneut erkannt. |
| Schräglage | Die normale Seitenerkennung scheitert manchmal an stark schrägen Belegen auf einer größeren Scanfläche. | Eine zusätzliche lokale Winkelschätzung orientiert sich an Textzeilen. |
| Suchqualität | Unsicherer OCR-Text kann die Suche und RAG-Abschnitte beeinträchtigen. | Seiten mit gemessener Confidence unter 50 werden aus den entsprechenden Indizes ausgeschlossen. |
| Nachbearbeitung | Problematische Seiten sind schwer gezielt zu finden. | Der Posteingang bietet „Ohne erkannten Text“; die Detailansicht bietet „OCR-Qualität prüfen“. |
| Anzeige | Viele einzelne OCR-Fragmente erzeugen eine sehr lange Textspalte. | Solche OCR-Seiten werden im Text-Reiter automatisch kompakt angezeigt; die Zeilenumbrüche bleiben abrufbar. |

## So läuft die Verarbeitung ab

```text
Original nur lesen
       |
       v
Vorhandene Textebene je Seite lesen und bewerten
       |
       v
Bei Bedarf OCR mit OCRmyPDF
       |
       +-- Text brauchbar? -------------------------------+
       |                                                  |
       v                                                  |
Bei schwachem Text und aktivierter Schräglagenkorrektur:    |
Tesseract, bei PDFs mit Rasterung in 300 dpi                |
       |                                                  |
       v                                                  |
Noch schwach oder Confidence unter 50?                     |
Zusätzliche Winkelschätzung und alternative Seitenanalyse  |
       |                                                  |
       v                                                  |
Nur ein besseres Ergebnis übernehmen                      |
       |                                                  |
       +--------------------------------------------------+
       |
       v
Text und gegebenenfalls Confidence je Seite speichern
       |
       +-- Confidence unter 50: sichtbar, nicht indexiert
       |
       +-- Ab 50 oder unbekannt: für Indexierung zugelassen
       |
       v
Suchindex und Abschnitte aufbauen -> lokale KI / Embeddings
```

Die zusätzliche Winkelschätzung nutzt Python und Pillow lokal. Auf einem verkleinerten
Schwarz-Weiß-Bild werden Winkel von −40° bis +40° untersucht und eindeutige Kandidaten
feiner geprüft. Nur bei ausreichend deutlichem Signal wird eine gedrehte Arbeitskopie erzeugt.
Tesseract versucht darauf die normale bzw. eine alternative Erkennung verstreuter Textbereiche.

Verglichen werden Textqualität, Umfang und – soweit verfügbar – Confidence. Eine längere
Ausgabe ist nicht automatisch besser. Gute Seiten werden nicht pauschal durch diese
Nachbearbeitung geschickt. Beim automatischen Zusatzlauf nach OCRmyPDF werden bei PDFs
höchstens fünf schwache Seiten je Lauf geprüft; Größen- und Prozesszeitlimits begrenzen den Aufwand.

## Wie Confidence in Suche und Embeddings eingeht

Tesseract liefert Wortkonfidenzen. Daraus wird pro Seite ein nach Wortlänge gewichteter Mittelwert
zwischen 0 und 100 gebildet.

- **Unter 50:** Der Text bleibt zur Prüfung gespeichert und sichtbar. Die Seite wird nicht für
  Volltextsuche, Kennungen, Suchlexikon oder Embedding-/Assistenten-Abschnitte verwendet.
- **Ab 50:** Die Seite ist für die Indexierung zugelassen.
- **Unbekannt:** Insbesondere OCRmyPDF-Ergebnisse liefern in der aktuellen Pipeline keinen
  solchen Wert. Diese Seiten bleiben für die Indexierung zugelassen, werden aber ausdrücklich
  als „Confidence unbekannt“ angezeigt und können gezielt mit Tesseract geprüft werden.

Es handelt sich um einen **Schwellenfilter**, nicht um eine Confidence-Gewichtung des Rankings
oder der Vektoren. Eine Confidence von 77,4 bedeutet auch nicht, dass 77,4 % der Inhalte richtig
erkannt wurden. Sie ist ein technischer Hinweis und ersetzt keine fachliche Prüfung.

## Beispiel 1: Grundriss und Flächenaufstellung

Die folgenden Screenshots zeigen dasselbe zweitseitige Dokument vor und nach einer
erneuten OCR-Verarbeitung.

### Vorher: kein Text erkannt

Die Vorlage war in der PDF-Ansicht sichtbar, beide Seiten hatten aber keinen extrahierten Text.
HomeDMS zeigte den Hinweis „Kein Text erkannt“.

![Vorher: zweitseitiger Scan ohne erkannten Text](images/ocr-grundriss-vorher.png)

### Nachher: Text vorhanden, Grenzen sichtbar

Nach der erneuten Verarbeitung sind Texte aus beiden Seiten vorhanden. Die zweite Seite enthält
Raumbezeichnungen und Zahlen aus der Flächenaufstellung. Die erste Seite bleibt deutlich
fragmentiert: Ein Grundriss mit Linien, Maßketten und gedrehten Beschriftungen ist kein normaler
Fließtext.

Der Text-Reiter stellt viele sehr kurze OCR-Zeilen automatisch kompakt dar. Mit
„Zeilenumbrüche anzeigen“ lässt sich die ursprüngliche Darstellung wieder einblenden.
„Kompakt anzeigen“ steht auch für andere OCR-Seiten zur Verfügung.

![Nachher: OCR-Text, Confidence-Hinweis und kompakte Darstellung der fragmentierten ersten Seite](images/ocr-grundriss-nachher.png)

**Wichtig:** Die kompakte Anzeige verbessert nur die Lesbarkeit. Sie repariert keine
Erkennungsfehler und verändert weder gespeicherten bzw. kopierten Text noch den Suchindex.
Auch die im Screenshot angezeigte KI-Zuordnung „Kontoauszug“ ist für diesen Grundriss falsch.
Das Beispiel zeigt daher Fortschritt bei der Texterkennung, aber keine fehlerfreie
Dokumentanalyse. Für beide Seiten ist die Confidence in diesem OCRmyPDF-Ergebnis noch unbekannt.

## Beispiel 2: stark schräger Kassenbon

Bei einem einseitigen A4-Scan lag der Kassenbon stark schräg auf der Seite. Die bisherige
OCRmyPDF-Verarbeitung meldete Erfolg, lieferte aber keinen Text. Auch der direkte
Standard-Tesseract-Lauf fand zunächst keine Wörter.

### Vorher: sichtbarer Beleg, aber kein erkannter Text

Links ist der schräg gescannte Kassenbon zu sehen. Rechts zeigt der Text-Reiter
„(kein Text auf dieser Seite)“ und „Confidence unbekannt“.

![Kassenbon vorher: schräger Scan links, leere OCR-Textansicht rechts](images/ocr-kassenbon-vorher.png)

### Nachher: erkannter Text mit Confidence

Links bleibt die Vorlage unverändert schräg sichtbar. Rechts stehen nun erkannte Artikel,
Preise und Zahlungsangaben; der Seitenkopf zeigt „OCR-Konfidenz: 77,4 / 100“.
Die Drehkorrektur wurde nur für die Texterkennung auf einer Arbeitskopie durchgeführt.
Die Ausgabe ist noch nicht fehlerfrei – insbesondere Zahlen und zusammengezogene Spalten
müssen geprüft werden.

![Kassenbon nachher: unveränderter Scan links und erkannter OCR-Text mit Confidence 77,4 rechts](images/ocr-kassenbon-nachher.png)

### Gemessenes Ergebnis

Die zusätzliche Winkelschätzung erkannte eine Schräglage von ungefähr 29,5°. Nach der
Korrektur und erneuten Erkennung ergab die Überprüfung im laufenden System:

| Messung | Vorher | Nachher |
|---|---:|---:|
| Erkannte Wörter | 0 | 148 |
| Gespeicherte Textzeichen | 0 | 1.224 |
| Seitenweise Tesseract-Confidence | unbekannt | 77,4 / 100 |
| Such-/Embedding-Abschnitte | kein OCR-Text als Grundlage | 2 |

Unter anderem wurden „Miele“, „Barverkauf“ und „Kartenzahlung“ erkannt.
Volltexttreffer auf den OCR-Text sowie zwei gespeicherte Embeddings wurden geprüft.
Die lokale KI ordnete den Beleg als „Rechnung“ ein; auch diese Zuordnung muss geprüft werden.

Der Begriff „Staubsauger“ wurde im OCR-Text nicht erkannt. Ein Treffer über einen vorhandenen
Dateinamen oder Titel wäre deshalb kein Beweis, dass dieser Begriff auch auf dem Beleg erkannt wurde.
Die Originaldatei wurde nicht verändert. Hier sind nur die bereitgestellten Screenshots
eingebunden, nicht die PDF-Datei.

## Problematische Dokumente finden und erneut prüfen

1. Öffnen Sie **Posteingang → Ohne erkannten Text**.
2. Öffnen Sie das betreffende Dokument und prüfen Sie die Vorlage.
3. Wählen Sie im Reiter **Text → Mit Tesseract erneut erkennen** oder im Dokumentmenü
   **OCR-Qualität prüfen**.
4. Kontrollieren Sie nach Abschluss Text, Confidence und KI-Vorschläge.

Die gezielte OCR-Prüfung betrifft OCR-Seiten mit niedriger oder unbekannter Confidence.
Andere gespeicherte Seiten bleiben erhalten; ein fehlgeschlagenes oder leeres Ergebnis
der gezielten Prüfung löscht keinen zuvor vorhandenen Text.

Der Posteingangsfilter zeigt nur noch nicht als geprüft markierte Dokumente mit abgeschlossener
Indexierung und ohne Text auf sämtlichen Seiten. Einzelne leere Seiten in sonst lesbaren
Dokumenten und Seiten mit vorhandenem, aber unsicherem Text fallen nicht darunter.
Fehlgeschlagene Dokumente finden Sie unter „Fehlgeschlagen“.

## Aktuelle Grenzen

- Bestandsdokumente werden wegen dieser OCR-Erweiterung nicht automatisch vollständig neu verarbeitet.
- Tabellenstruktur, handschriftliche Beschriftungen und komplexe Grundrisse werden nicht zuverlässig rekonstruiert.
- Eine unbekannte Confidence bedeutet nicht „gute Qualität“; diese Seiten werden derzeit nicht automatisch ausgeschlossen.
- Die abgeleitete OCR-PDF-Kopie kann weiterhin die ältere Textebene enthalten. Der Text-Reiter,
  die DMS-Suche und die Embedding-Abschnitte verwenden den verbesserten gespeicherten Text;
  die Suche direkt innerhalb der PDF-Ansicht kann daher abweichen.
- Die Schräglagenkorrektur arbeitet mit einer Heuristik. Sie garantiert nicht für jede Vorlage bessere Ergebnisse.
- Die OCR läuft lokal, ohne einen externen OCR-Dienst. Nachgelagerte KI-Schritte verwenden die konfigurierte Ollama-Instanz.

## Weiterführend

- [Dokumentverarbeitung und OCR](../06-document-processing.md#ocrmypdf-und-tesseract)
- [Posteingang und Benutzerhandbuch](../14-user-guide.md)
- [OCR-Strategie im Quellcode](../../src/Dms.Infrastructure/Ocr/OcrService.cs)
- [Lokale Schräglagenkorrektur](../../src/Dms.Infrastructure/Ocr/Deskew.py)
- [Confidence-Regel](../../src/Dms.Core/Domain/OcrQualityRules.cs)
