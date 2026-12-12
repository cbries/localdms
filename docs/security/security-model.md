# Security Model

## Intended environment

LocalDMS is intended for a trusted home or private network. It is not documented or tested as a public Internet
application.

## Trust boundaries

- browser to web application;
- web/worker to PostgreSQL;
- web/worker to the configured Ollama endpoint;
- worker to local OCR/PDF/Office tools;
- worker to source mounts and managed storage;
- administrator to configuration and model management APIs.

## Authentication and authorization

ASP.NET Identity is backed by PostgreSQL. The application default fallback policy requires authentication. `Editors`
and `Admins` policies protect write and administrative operations as implemented in the web application.

The setup route is intentionally limited to initial setup. Public exposure remains a high-risk deployment choice.

## HTTP and network

The default Compose setup publishes HTTP on all interfaces unless `.env` or the installer changes binding. TLS,
authentication transport, reverse-proxy trust, and remote Ollama security must be configured and reviewed for each
deployment.

## Data integrity

Source folders are mounted read-only in the Compose configuration. Managed copies are written to the application data
directory through storage services. Untrusted files are handled through OCR and extraction processes with bounded
process runners where implemented.

## Known limitations

- no claim of compliance with GDPR or other privacy regulations;
- no claim of penetration-test or production-readiness certification;
- no automatic guarantee against model hallucination or OCR errors;
- no automatic guarantee against data loss from host, database, or volume misconfiguration;
- remote HTTP services may expose document-derived text.
