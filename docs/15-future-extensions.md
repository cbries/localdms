# 15 Erweiterungsmöglichkeiten

Dieses Kapitel beschreibt mögliche nächste Schritte, keine bereits implementierten Funktionen oder Zusagen.

## Architekturverträgliche Ansatzpunkte

- **Weitere Extraktoren:** Neue Dateiformate können als isolierte Extraktionsschritte ergänzt werden. Externe Programme
  müssen über `ProcessRunner` mit argumentierter Prozessstart-API, Zeitlimit und Prozessbaum-Abbruch aufgerufen werden.
- **Zusätzliche Metadaten:** Neue Felder benötigen eine klare Herkunft und Belegregel. KI-Vorschläge dürfen manuelle,
  gesperrte Werte nicht überschreiben.
- **Weitere Embedding-Modelle:** Die Modellregistrierung und Indexverwaltung sind modellbezogen. Wechsel,
  Dimensionen und Datenre-Embedding müssen mit realen Dokumenten geprüft werden.
- **Mehrsprachigkeit:** Textsuche, OCR-Sprachen, Stemming und semantische Schwellen sind getrennte Anliegen; Änderungen
  sollten zunächst mit einem repräsentativen mehrsprachigen Korpus evaluiert werden.
- **Betriebsintegration:** Metriken und Healthchecks können für lokale Überwachung weiter ausgewertet werden, ohne
  externe Telemetrie oder eine neue Laufzeitabhängigkeit einzuführen.

## Vorgehen für Änderungen

Neue fachliche Logik gehört in `Dms.Core`, I/O und Integrationen in `Dms.Infrastructure`, Oberflächen und Endpunkte in
`Dms.Web`, Hintergrundverarbeitung in `Dms.Worker`. Ergänzen Sie passende Unit- oder Integrationstests, Migrationen
falls erforderlich und die betroffenen Kapitel dieser Dokumentation. Bei geänderten Verarbeitungsergebnissen prüfen
Sie außerdem Pipeline-Versionen und die Folgen für bereits gespeicherte Dokumente.

Verbindliche Entwicklungsregeln und Build-/Testbefehle stehen in [AGENTS.md](../AGENTS.md).
