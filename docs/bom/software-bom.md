# Software Bill of Materials

| Component | Version/Source | Purpose | Required |
|---|---|---|---|
| .NET 10 | `global.json`, SDK 10.0.x | Application runtime/build | Yes |
| ASP.NET Core/Razor Pages | .NET shared framework | Web application | Yes |
| EF Core 10 | NuGet, 10.0.16 | Persistence and migrations | Yes |
| Npgsql 10.0.4 | NuGet | PostgreSQL provider | Yes |
| PdfPig 0.1.16 | NuGet | PDF text and page processing | Yes |
| DocumentFormat.OpenXml 3.5.1 | NuGet | Office document processing | Yes |
| MimeKit 5.1.0 | NuGet | Email parsing | Yes |
| MSGReader 6.2.1 | NuGet | Outlook message parsing | Yes |
| PostgreSQL 17 | `pgvector/pgvector:pg17` | Database and vector storage | Yes |
| Tailwind CSS 4.3.5 | npm | CSS framework | Yes |
| Font Awesome Free 7.3.1 | npm | Icons | Yes |
| pdf.js 6.5.438 | npm | Browser PDF rendering | Yes |
| OCRmyPDF, Tesseract, Poppler | Ubuntu worker image | OCR and PDF processing | OCR required |
| LibreOffice | Optional Ubuntu worker image package | Legacy Office and previews | Optional |
| Ollama | Optional container or external URL | Classification, embeddings, assistant | Optional at runtime |
| xUnit v3 / Testcontainers | NuGet, test-only | Unit/integration tests | Development |

Exact direct and transitive dependencies can be enumerated with:

```bash
dotnet list Dms.slnx package --include-transitive
```

Third-party licenses are not automatically guaranteed complete; see [THIRD_PARTY_NOTICES.md](../../THIRD_PARTY_NOTICES.md).

## CycloneDX SBOM

The following CycloneDX JSON 1.7 artifacts are generated locally or by GitHub Actions:

- NuGet application dependencies;
- the `localdms-web:latest` image;
- the `localdms-worker:latest` image;
- the `pgvector/pgvector:pg17` database image.

Generate them locally:

```bash
./scripts/generate-sbom.sh build-artifacts/sbom
```

The GitHub Actions job `Generate CycloneDX SBOM` uploads the generated files as the `cyclonedx-sbom` workflow artifact
for 90 days. The pinned tool versions are CycloneDX for .NET 6.3.2 and Syft 1.57.2.
