# 13 Leistung

## Messwerte

Die folgenden Werte stammen aus den dokumentierten E2E-Läufen auf einem CPU-only-Testrechner mit 16 CPUs und 62 GiB
RAM. Sie sind Orientierung, keine zugesicherten Mindestwerte; Modell, Dokument, NAS, Speicher und Parallelität
beeinflussen die Ergebnisse.

| Arbeitsschritt | Gemessener Bereich |
|---|---:|
| OCR einer gescannten A4-Seite inklusive Indexierung | 2,5–3,7 s |
| Klassifizierung mit `llama3.2:3b` | 32–94 s je Dokument |
| Klassifizierung mit `gemma4:e4b` | 71–149 s je Dokument |
| Embeddings | 0,1–3,1 s je Dokument |
| Klassische Suche | 66–160 ms |
| Erste semantische Anfrage mit Modellstart | etwa 2,2 s |
| Assistent mit kleinem lokalem Modell | 18–68 s je Antwort |

Containergrößen im getesteten Build: Web etwa 309 MB, Worker etwa 895 MB, PostgreSQL/pgvector etwa 486 MB; Ollama
mit geladenem Modell etwa 5,14 GB. Gemessener Modellspeicher: `gemma4:e4b` etwa 9,6 GB, `llama3.2:3b` etwa 3,1 GB
und `bge-m3` etwa 1,2 GB. Werte sind abhängig von Image- und Modellversion.

## Stellschrauben

- Wählen Sie ein Modell, das zum verfügbaren RAM und zur gewünschten Qualität passt. Die Voreinstellung „Automatisch“
  wählt aus den konfigurierten Präferenzlisten.
- Die Parallelität von OCR und KI lässt sich in den Einstellungen begrenzen. Mehr KI-Parallelität erhöht nicht
  automatisch den Durchsatz und kann lokal den Arbeitsspeicher erschöpfen.
- Ein längeres „Modell im Speicher halten“ verringert erneute Ladezeiten, belegt aber länger RAM/VRAM.
- Die semantische Suche verwendet Chunks mit konfigurierbarer Größe und Überlappung. Änderungen stoßen die
  Neubildung der Chunks und Embeddings an.
- Bei großen Scans können OCR-Zeitlimit und Job-Zeitlimit gemeinsam relevant sein; beachten Sie die Hinweise in
  [Dokumentverarbeitung](06-document-processing.md).

## Interpretation

Textextraktion, OCR und klassische Suche sind weitgehend unabhängig von der KI-Lane. Wenn Ollama nicht erreichbar ist,
bleiben diese Schritte nutzbar. Ein kleineres Modell beschleunigt typischerweise die Verarbeitung, kann aber weniger
präzise Klassifizierungen oder kürzere Assistentenantworten liefern. Vergleichen Sie deshalb Relevanz, Durchsatz und
Speicherverbrauch auf Ihrem eigenen Bestand, bevor Sie globale Einstellungen ändern.
