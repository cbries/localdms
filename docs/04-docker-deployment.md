# 4 Docker-Betrieb

## Standardbetrieb

Die Datei `docker-compose.yml` startet Web, Worker und PostgreSQL. Die Weboberfläche wird standardmäßig auf Port
`8080` veröffentlicht; die Datenbank erhält keinen Host-Port. Web und Worker laufen ohne root, mit read-only
Containerdateisystem, `cap_drop: ALL` und `no-new-privileges`. Beschreibbare Daten liegen in Bind-Mounts bzw. im
PostgreSQL-Volume.

Die wichtigsten täglichen Befehle:

```bash
docker compose up -d
docker compose ps
docker compose logs -f web worker
docker compose stop
docker compose start
```

## Compose-Varianten

Mit `COMPOSE_FILE` in `.env` können mehrere Compose-Dateien mit `:` verbunden werden:

| Datei | Zweck |
|---|---|
| `docker-compose.hostnet.yml` | Host-Netzwerk, etwa wenn Ollama auf dem Host nur an Loopback lauscht |
| `docker-compose.ollama.yml` | zusätzlicher Ollama-Container |
| `docker-compose.gpu.yml` | NVIDIA-GPU-Unterstützung für den Ollama-Container |
| `docker-compose.gpu-monitor.yml` | NVIDIA-GPU-Messwerte im Worker, auch bei Host-Ollama |
| `docker-compose.selinux.yml` | SELinux-spezifische Mount-Optionen |
| `docker-compose.dev.yml` | Entwicklungsbetrieb mit lokal erreichbarem PostgreSQL-Port |
| `docker-compose.storage.yml` | PostgreSQL-Daten in einem Host-Verzeichnis statt im Docker-Volume |

Beispiel für einen eigenen Ollama-Container: Der Installer setzt die passende Kombination in `.env`; bevorzugen Sie
daher `./scripts/install.sh --ollama container`, statt Compose-Overrides manuell zusammenzustellen.

### PostgreSQL-Daten in einem Host-Verzeichnis

Optional bindet `docker-compose.storage.yml` das PostgreSQL-Datenverzeichnis vom Host ein. Der Standardpfad
`/var/lib/localdms/postgres` folgt der Linux-Konvention für veränderliche Anwendungsdaten; `/usr/share` ist dafür
nicht vorgesehen. Der Ordner muss vor dem Start existieren und für den PostgreSQL-Prozess beschreibbar sein.
Abweichungen konfigurieren Sie über `DMS_POSTGRES_DATA_DIR` in `.env`. Aktivieren Sie das Override über
`COMPOSE_FILE=docker-compose.yml:docker-compose.storage.yml`. Ohne dieses Override bleibt das benannte Docker-Volume
`pgdata` unverändert in Verwendung.

Für GPU-Messwerte ergänzen Sie `docker-compose.gpu-monitor.yml` in `COMPOSE_FILE` und starten den Worker mit
`docker compose up -d --no-deps worker` neu. Der NVIDIA-Treiber und das NVIDIA Container Toolkit müssen auf dem
Docker-Host eingerichtet sein. Der Worker erhält GPU-Gerätezugriff für die lokale Überwachung; bei einem Ollama-Server
auf einem anderen Rechner zeigen diese Messwerte die GPU des Docker-Hosts und nicht die des Ollama-Servers.
GPU-Zuweisung und Messwerte garantieren keine GPU-Inferenz: Prüfen Sie beim geladenen Modell die `PROCESSOR`-Spalte
von `docker compose exec ollama ollama ps` bzw. `ollama ps` auf dem Ollama-Host.

## Weitere NAS-Ordner einbinden

Der Quellordner wird als `/sources` read-only an Web und Worker eingebunden. Für einen zweiten NAS-Mount legen Sie im
Host-Quellordner zuerst einen leeren Mountpunkt an und ergänzen dann den Bind-Mount in `docker-compose.local.yml` für
**beide** Dienste:

```yaml
- type: bind
  source: /mnt/nas2
  target: /sources/nas2
  read_only: true
  bind:
    create_host_path: false
```

Die lokale Override-Datei müssen Sie zusätzlich in `COMPOSE_FILE` aufnehmen. Ein nicht vorhandener Host-Mountpunkt
führt absichtlich zu einem Startfehler, statt still einen leeren Ordner anzulegen. Weitere zulässige Wurzeln können
alternativ mit `Storage__AllowedSourceRoots__0` und `Storage__AllowedSourceRoots__1` konfiguriert werden.

## Betrieb hinter einem Proxy

Ein Reverse Proxy soll nur dann als vertrauenswürdig gelten, wenn seine Forwarded-Header explizit konfiguriert sind.
Setzen Sie `DMS_TRUST_FORWARDED_HEADERS=true` und geben Sie die tatsächlichen Proxy-Adressen über
`DMS_TRUSTED_PROXIES` an. Veröffentlichen Sie die Anwendung nicht ungeschützt im Internet; für Fernzugriff empfiehlt
sich ein VPN. Weitere Details: [Sicherheit](10-security.md).
