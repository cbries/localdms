# 7 Datenbankschema

## Überblick

LocalDMS verwendet PostgreSQL 17 mit den Erweiterungen `vector`, `pg_trgm` und `unaccent`. EF Core 10 mit Npgsql bildet
die relationalen Domänenmodelle ab; Tabellennamen verwenden `snake_case`. Migrationen liegen in
[`Data/Migrations`](../src/Dms.Infrastructure/Data/Migrations/). Das Schema wird beim Start der Webanwendung
standardmäßig automatisch migriert.

## Fachliche Tabellen

| Bereich | Tabellen / Inhalte |
|---|---|
| Dokumente und Quellen | `documents`, `document_sources`, `document_locations`, `document_versions`, `document_pages` |
| Text- und KI-Suche | `document_chunks`, `document_embeddings`, `embedding_models`, `document_identifiers`, `search_terms` |
| Klassifizierung | `document_fields`, `ai_analyses`, `document_types`, `categories`, `correspondents`, `tags`, `document_tags`, `correction_rules` |
| Verarbeitung | `processing_jobs`, `processing_events`, `document_steps`, `worker_status` |
| Anwendung und Nachvollziehbarkeit | `application_settings`, `audit_events`, `saved_searches`, `recent_views`, `data_protection_keys` |

Die genaue Modellkonfiguration befindet sich in [`DmsDbContext.cs`](../src/Dms.Infrastructure/Data/DmsDbContext.cs) und
[`Entities.cs`](../src/Dms.Infrastructure/Data/Entities.cs).

## Suche und Vektoren

Volltextspalten werden mit PostgreSQL-Textsuche und GIN-Indizes abgefragt. Für Tippfehler- und Kennungssuche werden
Trigramm-Indizes aus `pg_trgm` verwendet. `unaccent` unterstützt akzentunabhängige Suche.

Vektorspalten werden nicht über ein EF-Core-Paket gemappt: Die `vector`-Spalte hat keine feste Dimension; Lesen und
Schreiben erfolgen mit parametrisiertem SQL. Pro aktivem Embedding-Modell wird ein partieller HNSW-Index angelegt.
Details zu Abfragen und Indizes finden Sie in der [Sucharchitektur](08-search-architecture.md).

## Migrationen und Entwicklung

Migrationen laufen im regulären Start über `Database:AutoMigrate` (Standard `true`). Für Wartung kann die Anwendung
mit `--migrate-only` gestartet werden. Neue Migrationen erzeugen Sie nach Wiederherstellung der lokalen .NET-Tools:

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/Dms.Infrastructure --startup-project src/Dms.Infrastructure
```

Die Design-Time-Factory verwendet `ConnectionStrings__Dms`; Details stehen in [AGENTS.md](../AGENTS.md). Vor
Produktivänderungen ist eine [Sicherung](11-backup-and-restore.md) anzulegen.
