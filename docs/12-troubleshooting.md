# 12 Fehlerbehebung

## Erste Diagnose

```bash
./scripts/healthcheck.sh --wait 120
docker compose ps
docker compose logs --tail 200 web worker postgres
```

Der Healthcheck liefert Exit-Code 0 bei ordnungsgemäßem Zustand, 1 bei Warnungen und 2 bei Fehlern. Ereignisse zur
Dokumentenverarbeitung finden Sie zusätzlich unter **Verarbeitung**; Werkzeugmeldungen erscheinen im Filter
**Werkzeuge**.

## Häufige Probleme

| Symptom | Prüfen / Maßnahme |
|---|---|
| Weboberfläche nicht erreichbar | `docker compose ps`, Port in `.env`, Firewall und `DMS_BIND_ADDRESS` prüfen |
| PostgreSQL startet nicht | Passwort und freien Speicher prüfen; Logs mit `docker compose logs postgres` lesen |
| Quelle wird als offline angezeigt | Prüfen, ob NAS-Mount und Quellordner auf dem Host tatsächlich verfügbar sind; erst danach den Scan wiederholen |
| Dokument bleibt wartend | Verarbeitung global pausiert? Worker gesund? Bei KI-Jobs Ollama-Status und verfügbares Modell prüfen |
| OCR liefert keinen Text | Dokumenttyp, OCR-Einstellung, Sprache sowie Werkzeugprotokoll prüfen; extrem große oder beschädigte Seiten können Grenzen erreichen |
| Klassische Suche findet Dokument, Bedeutungssuche nicht | Embedding-Modell, KI- und Semantiksucheinstellungen prüfen; Embeddings können noch ausstehen |
| Semantische Suche fällt auf klassische Suche zurück | Ollama-Erreichbarkeit, Embedding-Modell, Abfragelänge und Wartezeit prüfen; der Hinweis zeigt den Rückfall an |
| „KI nicht erreichbar“ | Erreichbares Ollama kann trotzdem kein passendes Modell haben. Modellseite prüfen; der Worker holt solche Dokumente periodisch nach, sobald ein Modell verfügbar ist |
| „KI-Fehler“ nach Zeitüberschreitung | Bei erreichbarem Ollama zählt ein Anfrage-Timeout als Fehlversuch. Zeitlimit unter **Einstellungen → Allgemein → Ollama-Verbindung** erhöhen oder ein kleineres Modell wählen; erschöpfte Jobs manuell erneut starten |
| KI-Analyse eines Dokuments läuft immer bis zum Zeitlimit, obwohl andere in Sekunden fertig sind | Fast immer eine unbrauchbare Textebene (Zeichensalat durch defekte Schriftkodierung, z. B. bei Kontoauszügen: im Reiter „Text“ steht „hontoauszug vom 2VK04K2023“). Seit Pipeline-Version 2 wird das erkannt und per OCR ersetzt; nach einem Update **Einstellungen → System & Wartung → Textqualität prüfen** ausführen oder die automatische Wartung (10 Minuten) abwarten. Einzelne Dokumente: „Neu verarbeiten → OCR“. |
| Modell lädt sehr lange / Speicher reicht nicht | Kleineres Modell oder geringere Parallelität verwenden; lokalen Arbeitsspeicher berücksichtigen |
| Sicherung schlägt fehl | Freien Speicher, laufenden PostgreSQL-Container und Schreibrechte des Sicherungsziels prüfen |

Bei unerwarteten Ergebnissen notieren Sie Dokument-ID, Jobtyp, Zeitpunkt und relevante Meldung. Teilen Sie keine
Dokumentinhalte, Passwörter oder vollständigen Protokolle mit personenbezogenen Daten.

Weitere Details: [Dokumentverarbeitung](06-document-processing.md), [Lokale KI](09-local-ai-and-ollama.md) und
[Sicherung](11-backup-and-restore.md).
