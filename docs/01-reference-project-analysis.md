# 1 Analyse des Referenzprojekts

## Ausgangspunkt

Als fachliche und technische Referenz diente das lokale Werkzeug [AnalyseDocs](../../analyseDocs/README.md). Es verarbeitet
Dokumente mit .NET und einem lokalen Ollama-Modell, kann Vorschläge zunächst in einem überprüfbaren Plan sammeln und
bewahrt beim Kopieren die Originale. Die Referenz ist ein datei- und planorientiertes Analysewerkzeug; LocalDMS wurde
dagegen als dauerhaftes Archiv mit Datenbank, Weboberfläche und wiederaufnehmbarer Verarbeitung entworfen.

## Übernommene Erkenntnisse

- Dokumente und Seitenbilder verbleiben lokal; für KI-Aufrufe wird ein lokal betriebener Ollama-Endpunkt verwendet.
- Vorschläge einer KI sind nicht automatisch vertrauenswürdig. LocalDMS prüft erkannte Werte gegen Textbelege und lässt
  manuelle Korrekturen Vorrang haben.
- Originaldateien sollen geschützt und abgeleitete Dateien getrennt gespeichert werden.
- Container und Weboberfläche sollen lokale Ressourcen und Pfade ausdrücklich begrenzen.
- OCR und Textextraktion sind notwendige, voneinander unterscheidbare Schritte; OCR-Ergebnisse benötigen
  Qualitätskontrollen.

## Abgrenzung

AnalyseDocs bietet einen Arbeitsablauf für einzelne Analysen und Pläne. LocalDMS ergänzt dafür eine persistente
PostgreSQL-Datenbank, Quellenverwaltung, Duplikat- und Verschiebungserkennung, Suchindex, Kennungen, Hintergrundjobs,
Benutzerrollen, Audit, Sicherung und Wiederherstellung. Es wurde kein Laufzeitdienst von AnalyseDocs eingebunden;
LocalDMS hat eigene Domänenmodelle, Pipeline und Weboberfläche.

Die Details der Referenz sind in deren [README](../../analyseDocs/README.md) und Quelltext dokumentiert. Die Referenz
wurde bei dieser Umsetzung nur lesend betrachtet und nicht geändert.

## Konsequenzen für LocalDMS

Die daraus abgeleiteten Sicherheits- und Architekturentscheidungen stehen in [Architektur](02-architecture.md) und
[Sicherheit](10-security.md). Der Importmodus „Referenz“ bindet den Quellenordner zusätzlich technisch read-only ein;
für verwaltete Ablage erstellt LocalDMS eine getrennte Kopie.
