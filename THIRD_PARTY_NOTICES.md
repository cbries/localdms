# Third-Party Notices

LocalDMS is distributed under the MIT License, but third-party software, Docker images, fonts, icons, JavaScript
libraries, OCR tools, database extensions, and AI models remain subject to their respective licenses.

The following classifications are based on package manifests and repository inspection. They are not a legal opinion.
Complete license review must be repeated for container images and downloaded models before an official release.

## Application dependencies

The .NET dependency set includes ASP.NET Core, Entity Framework Core, Npgsql, PdfPig, DocumentFormat.OpenXml,
MimeKit, MSGReader, EFCore.NamingConventions, and Testcontainers/xUnit packages. Exact resolved versions are recorded
by `dotnet list Dms.slnx package --include-transitive`.

The web frontend includes Tailwind CSS, Font Awesome, and pdf.js. Versions are defined in
[src/Dms.Web/package.json](src/Dms.Web/package.json). Assets are copied locally at build time; the application is not
configured to load these assets from a CDN.

## Runtime components

- PostgreSQL 17 and the `pgvector`, `pg_trgm`, and `unaccent` extensions;
- Docker base images declared in [docker/](docker/);
- OCRmyPDF, Tesseract, Poppler tools, and LibreOffice when enabled;
- Ollama and user-selected models.

Each component's upstream license and image/model terms apply. Model-specific licenses can differ from the application
license. Do not redistribute model weights through this repository.

## Unresolved items

No complete automated license inventory or container image/license scan is guaranteed in this repository. Third-party
legal review and a reproducible CycloneDX/SBOM process should be completed before a release if distribution obligations
require it.
