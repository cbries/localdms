# Contributing

Thank you for considering a contribution to LocalDMS. The user interface and most project documentation are in German;
code identifiers and API names are in English.

## Before opening a pull request

- For substantial changes, open an issue first to agree on scope and behavior.
- Read [AGENTS.md](AGENTS.md) for architecture, repository conventions, privacy requirements, and commands.
- Do not include real documents, personal data, credentials, or local configuration in issues, tests, screenshots, or
  commits. Use generated fixtures and `tests/Dms.IntegrationTests/Infrastructure/SampleDocuments.cs`.
- Do not add CDN dependencies, telemetry, or runtime services beyond the configured Ollama endpoint without discussing
  the design first.

## Development requirements

- .NET SDK 10 (the required SDK and roll-forward policy are in `global.json`).
- Node.js 22.13 or later for the web assets.
- Docker for PostgreSQL-backed integration tests.

The development environment can be started with `./scripts/dev.sh`. It uses a local PostgreSQL container and starts the
web application and worker on the host.

## Validation

Run the relevant checks before submitting changes. For a full validation:

```bash
dotnet build Dms.slnx -c Release
dotnet test --project tests/Dms.UnitTests -c Release --no-build
DMS_TEST_REQUIRE_DB=1 dotnet test --project tests/Dms.IntegrationTests -c Release --no-build
dotnet format Dms.slnx --verify-no-changes --severity warn
```

Integration tests require Docker. `DMS_TEST_REQUIRE_DB=1` makes the test command fail rather than silently skip tests
when the database cannot be started. The web build creates its local frontend assets when they are missing.

## Implementation guidance

- Keep domain logic in `Dms.Core`; follow existing project boundaries and reuse established helpers.
- Pass cancellation tokens through asynchronous operations and use `TimeProvider` for testable time-dependent logic.
- Never write to source archive mounts. Resolve paths through the existing path-guarding and storage APIs.
- Use parameterized SQL. Treat document content and model responses as untrusted data.
- For database changes, add an EF Core migration and focused integration tests.
- For new or changed processing steps, follow the job rules, handler registration, and pipeline-version guidance in
  `AGENTS.md`.
- Add focused tests for new behavior and update directly related German and English documentation where appropriate.

## Pull requests

Describe the user-visible change, relevant implementation decisions, and validation performed. Call out migrations,
configuration changes, security implications, or checks that could not be run. Keep each pull request focused.
