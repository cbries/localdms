# Privacy

LocalDMS is designed for local document processing, but user configuration determines the AI endpoint and network
boundary.

## Data locations

- source archives are mounted read-only under `/sources`;
- managed originals and derived files are stored in the configured data directory;
- document metadata, OCR text, chunks, embeddings, and audit information are stored in PostgreSQL;
- temporary files and model caches are stored in container volumes or the configured host paths.

## Data flows

Document text is processed locally for import and OCR. If Ollama is configured, document-derived prompts or text can
leave the DMS host and be sent to the Ollama endpoint. No cloud AI service is required. Do not assume encryption for a
remote HTTP endpoint.

## Telemetry

No external telemetry service is declared in the application configuration. Dependency downloads, container pulls,
and model downloads are separate installation-time or user-initiated network operations.

## Operational recommendations

- bind the web interface to trusted networks;
- use loopback binding behind a TLS reverse proxy;
- use a VPN for remote access;
- use HTTPS or a protected network tunnel for remote Ollama;
- restrict source mounts to read-only;
- keep backups, logs, OCR output, and exports encrypted when they leave the host;
- redact document content and secrets from issue reports.
