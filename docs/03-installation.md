# 3 Installation

## Voraussetzungen

- Linux-Host mit Docker Engine und Docker Compose v2 (mindestens Compose 2.24 für die vorgesehene Compose-Konfiguration).
- Genügend Speicher für Container-Images, Datenbank, Dokumente und Modelle. Als grobe Orientierung: rund 1,7 GB für
  die Basis-Images, zusätzlich etwa 7 GB mit eigenem Ollama-Container. Modellgrößen kommen hinzu.
- Für komfortable lokale KI werden mindestens 16 GB RAM empfohlen. Ein kleineres Sprachmodell kann auf einem
  8-GB-System praktikabler sein; die Antwortzeiten hängen stark von Modell und Hardware ab.
- Ein Archivordner und ein beschreibbarer Datenordner auf dem Host. NAS-Pfade müssen vor dem Start eingehängt sein.

Ollama kann auf dem Host, in einem eigenen Container oder auf einem anderen erreichbaren Rechner laufen. Ohne Ollama
bleiben Import, OCR und klassische Suche nutzbar. Siehe [Lokale KI](09-local-ai-and-ollama.md).

## Installation mit dem Skript

Im Projektverzeichnis:

```bash
./scripts/install.sh
```

Das Skript richtet `.env` ein, erkennt die Ollama-Variante und startet die Container. Nützliche Optionen:

```bash
./scripts/install.sh --help
./scripts/install.sh --sources /mnt/nas/dokumente --data /srv/localdms --port 8080
./scripts/install.sh --local-only
./scripts/install.sh --ollama host
```

`--local-only` bindet die Weboberfläche an `127.0.0.1`; `--ollama` akzeptiert `auto`, `host`, `container`, `gpu` oder
eine URL. Die vorhandene `.env` bleibt bei erneutem Aufruf standardmäßig erhalten. Vor `--force` wird eine vorhandene
Konfiguration gesichert.

## Erster Start

1. Rufen Sie die vom Installationsskript angezeigte Adresse im Browser auf.
2. Legen Sie im einmaligen Einrichtungsassistenten das Administratorkonto an und wählen Sie den Dokumentenordner.
3. Öffnen Sie **Einstellungen → KI-Modelle**, prüfen Sie die Verbindung und installieren Sie bei Bedarf passende
   Modelle. Ein Modelldownload startet erst nach Bestätigung.
4. Fügen Sie Dokumente über den Eingangsordner oder die Schaltfläche **Hochladen** hinzu und prüfen Sie die
   Verarbeitungsanzeige.

## Manuelle Installation

```bash
cp .env.example .env
mkdir -p data sources
```

Setzen Sie in `.env` ein starkes, eigenes `POSTGRES_PASSWORD`. Danach:

```bash
docker compose up -d --build
docker compose ps
./scripts/healthcheck.sh --wait 120
```

Die vollständige Anleitung und häufige Betriebsabläufe stehen in der [Start- und Nutzungsanleitung](ANLEITUNG-START-UND-NUTZUNG.md).
