# 10 Sicherheit

## Einsatzgrenzen

LocalDMS ist für den privaten Betrieb im Heimnetz ausgelegt, nicht als direkt ins Internet veröffentlichter Dienst.
Geben Sie den Web-Port nicht ungefiltert frei. Für Fernzugriff verwenden Sie ein VPN; für HTTPS im Heimnetz einen
Reverse Proxy mit explizit konfigurierten vertrauenswürdigen Proxy-Adressen.

## Anmeldung und Berechtigungen

- Beim ersten Start erzwingt der Einrichtungsassistent die Erstellung des Administratorkontos.
- Ohne Anmeldung sind Seiten und API-Endpunkte standardmäßig nicht erreichbar (Fallback-Policy).
- Rollen sind Administrator, Benutzer und Leser. Schreibende Funktionen erfordern die Editor-Rolle; Verwaltungsendpunkte
  sind Administratoren vorbehalten.
- Nach fünf fehlgeschlagenen Anmeldeversuchen wird ein Konto fünf Minuten gesperrt. Der Login ist zusätzlich auf zehn
  Anfragen je Minute begrenzt.
- Zustandsändernde API-Aufrufe verlangen den Antiforgery-Header `RequestVerificationToken`.

## Dateien und Pfade

Quellordner werden im Container read-only eingebunden. Pfade aus Anfragen werden über `PathGuard` und
`StorageOptions` auf zulässige Wurzeln geprüft; Symlinks werden zurückgewiesen. Verwaltete Dateien werden atomar über
temporäre Datei und Umbenennung gespeichert. Diese Regeln verhindern nicht, dass privilegierte Host-Benutzer Dateien
ändern; sichern Sie den Host und seine Mounts entsprechend.

## Container und Weboberfläche

Web und Worker laufen als nicht privilegierter Benutzer, mit read-only Root-Dateisystem, ohne zusätzliche Linux-Caps
und mit `no-new-privileges`. Die Weboberfläche nutzt eine Content-Security-Policy ohne Inline-Skripte; lokale
Frontend-Abhängigkeiten werden aus dem Image bereitgestellt, nicht von CDNs nachgeladen.

## KI und Datenfluss

Dokumente werden nur an den von Ihnen konfigurierten Ollama-Endpunkt gesendet. Dokumentinhalt wird in Prompts als
Dateninhalt und nicht als Anweisung behandelt. KI-Felder werden gegen den Dokumenttext validiert; nicht belegte Werte
werden verworfen. Prüfen Sie besonders sensible Dokumente weiterhin selbst.

Es gibt keine externe Telemetrie zur Laufzeit. Modelldownloads und Container-Builds benötigen dagegen je nach
Konfiguration Internetzugriff. Zugangsdaten gehören ausschließlich in `.env` bzw. in die vorgesehene Konfiguration;
`.env` darf nicht versioniert oder weitergegeben werden.

## Betriebsmaßnahmen

Verwenden Sie ein starkes Datenbankpasswort, beschränken Sie Host- und Proxyzugriff, halten Sie Images aktuell und
prüfen Sie Sicherungen regelmäßig durch eine Wiederherstellung. Die Anwendung protokolliert administrative und
fachliche Änderungen im Audit; Datenaufbewahrung und Sicherheitsgrenzen sind in [Konfiguration](05-configuration.md)
beschrieben.
