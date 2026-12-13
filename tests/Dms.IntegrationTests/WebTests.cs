using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dms.Core.Domain;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Settings;
using Dms.IntegrationTests.Infrastructure;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dms.IntegrationTests;

/// <summary>Ende-zu-Ende über HTTP: Ersteinrichtung, Anmeldung, Rollen, Antiforgery, Upload und Sicherheits-Header.</summary>
public sealed class WebTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReclassifyAllIsAdminOnlyAntiforgeryProtectedAndWorksWithAutomaticClassificationDisabled()
    {
        await using var app = await WebApp.StartAsync(postgres);
        await app.CreateUserAsync("admin", Roles.Admin);
        await app.CreateUserAsync("reader", Roles.Reader);
        var admin = await app.SignInAsync("admin");
        var reader = await app.SignInAsync("reader");
        await app.Services.GetRequiredService<SettingsService>().UpdateAsync(s => s.Ai.AutoClassify = false, Ct);
        var document = new Document { Sha256 = new string('c', 64), Title = "Brief", Status = DocumentStatus.Completed };
        await using (var db = await app.DbAsync())
        {
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }

        var html = WebUtility.HtmlDecode(await admin.GetStringAsync("/Settings/System", Ct));
        Assert.Contains("Alle KI-Analysen erneut starten", html);
        Assert.Contains("data-confirm=", html);
        var denied = await reader.PostAsync("/Settings/System?handler=ReclassifyAll", new FormUrlEncodedContent([]), Ct);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Account/AccessDenied", denied.Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/Settings/System?handler=ReclassifyAll", new FormUrlEncodedContent([]), Ct)).StatusCode);
        var response = await WebApp.PostFormAsync(admin, "/Settings/System?handler=ReclassifyAll", [], "/Settings/System");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var result = WebUtility.HtmlDecode(await admin.GetStringAsync("/Settings/System", Ct));
        Assert.Contains("1 Dokument(e) für eine erneute KI-Analyse eingeplant", result);
        await using var after = await app.DbAsync();
        Assert.True(await after.Jobs.AnyAsync(j => j.DocumentId == document.Id && j.Type == JobType.Classify && j.Status == JobStatus.Pending, Ct));
    }

    [Fact]
    public async Task DocumentDetailsShowOriginalFileNameInHeader()
    {
        await using var app = await WebApp.StartAsync(postgres);
        await app.CreateUserAsync("admin", Roles.Admin);
        var client = await app.SignInAsync("admin");
        var document = new Document
        {
            Sha256 = new string('b', 64),
            Title = "Rechnung",
            OriginalFileName = "Original & <Rechnung>.pdf",
            Status = DocumentStatus.Completed,
            Locations =
            [
                new DocumentLocation
                {
                    Source = new DocumentSource { Name = "Archiv", RootPath = "/sources/archiv", Kind = SourceKind.Reference },
                    RelativePath = "Ordner & Ablage/Original.pdf",
                    Status = LocationStatus.Missing,
                },
            ],
        };
        await using (var db = await app.DbAsync())
        {
            document.Locations.Add(new DocumentLocation
            {
                Source = document.Locations[0].Source,
                RelativePath = "Zweitkopie/Original.pdf",
                Status = LocationStatus.Present,
            });
            db.Documents.Add(document);
            db.AiAnalyses.Add(new AiAnalysis
            {
                DocumentId = document.Id,
                RawResponse = """{"title":"Vorschlag <ungeprüft>"}""",
                ValidatedResult = "{}",
                Warnings = """["Vorschlag nicht übernommen"]""",
            });
            await db.SaveChangesAsync(Ct);
        }

        var html = await client.GetStringAsync($"/Documents/{document.Id}", Ct);
        var header = html[..html.IndexOf("data-viewer-section", StringComparison.Ordinal)];
        Assert.Contains("Originaldatei: Original &amp; &lt;Rechnung&gt;.pdf", header);
        Assert.Contains("Original &amp; &lt;Rechnung&gt;.pdf", html[header.Length..]);
        var filePanel = html[html.IndexOf("data-panel=\"file\"", StringComparison.Ordinal)..];
        Assert.Contains("/sources/archiv/Ordner &amp; Ablage/Original.pdf", filePanel);
        Assert.Contains("/sources/archiv/Zweitkopie/Original.pdf", filePanel);
        Assert.Contains("fehlt", filePanel);
        Assert.Contains("vorhanden", filePanel);
        Assert.Contains("KI-Rohvorschläge anzeigen", html);
        Assert.Contains("Vorschlag <ungeprüft>", WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("Vorschlag <ungeprüft>", html);
    }

    [Fact]
    public async Task EmptyOcrPageOffersConfidenceReviewInTheTextTab()
    {
        await using var app = await WebApp.StartAsync(postgres);
        await app.CreateUserAsync("admin", Roles.Admin);
        var client = await app.SignInAsync("admin");
        var document = new Document
        {
            Sha256 = new string('a', 64),
            Title = "Scan",
            Format = FileFormat.Pdf,
            Status = DocumentStatus.Completed,
            Pages = [new DocumentPage { PageNumber = 1, Source = PageTextSource.Ocr }],
        };
        await using (var db = await app.DbAsync())
        {
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }

        var details = WebUtility.HtmlDecode(await client.GetStringAsync($"/Documents/{document.Id}", Ct));
        Assert.Contains("OCR-Qualität prüfen", details);
        Assert.Contains("Mit Tesseract erneut erkennen", details);
        Assert.Contains("data-reprocess=\"OcrReview\"", details);
        Assert.Contains("Keine Fundorte bekannt.", details);
    }

    [Fact]
    public async Task InboxIdentifiesOpenDocumentsWithNoExtractedText()
    {
        await using var app = await WebApp.StartAsync(postgres);
        await app.CreateUserAsync("admin", Roles.Admin);
        var client = await app.SignInAsync("admin");

        static Document MakeDocument(int number, string title, DocumentStatus status = DocumentStatus.Completed,
            ReviewStatus review = ReviewStatus.New, StepStatus indexStatus = StepStatus.Succeeded, int? chars = 0)
        {
            var document = new Document
            {
                Sha256 = number.ToString("x64"),
                Title = title,
                OriginalFileName = title + ".pdf",
                Status = status,
                ReviewStatus = review,
                Steps = [new DocumentStep { Step = PipelineStep.Index, Status = indexStatus }],
            };
            if (chars is not null)
                document.Pages.Add(new DocumentPage { PageNumber = 1, CharCount = chars.Value, Text = new string('a', chars.Value) });
            return document;
        }

        var blank = MakeDocument(1, "Leerseite");
        var noPages = MakeDocument(2, "KeineSeiten", chars: null);
        var withText = MakeDocument(3, "MitText", chars: 5);
        var pending = MakeDocument(4, "NochInArbeit", DocumentStatus.Pending);
        var failed = MakeDocument(5, "IndexFehler", indexStatus: StepStatus.Failed);
        var reviewed = MakeDocument(6, "BereitsGeprueft", review: ReviewStatus.Reviewed);
        var deleted = MakeDocument(7, "Geloescht");
        deleted.DeletedAt = DateTimeOffset.UtcNow;
        await using (var db = await app.DbAsync())
        {
            db.Documents.AddRange(blank, noPages, withText, pending, failed, reviewed, deleted);
            await db.SaveChangesAsync(Ct);
            var filtered = await InboxQuery.Order(InboxQuery.Apply(db.Documents, "no-text")).Select(d => d.Id).ToListAsync(Ct);
            Assert.Equal(2, filtered.Count);
            Assert.Contains(blank.Id, filtered);
            Assert.Contains(noPages.Id, filtered);
        }

        var inbox = WebUtility.HtmlDecode(await client.GetStringAsync("/Inbox?filter=no-text", Ct));
        Assert.Contains("Leerseite", inbox);
        Assert.Contains("KeineSeiten", inbox);
        Assert.Contains("Kein Text erkannt", inbox);
        Assert.Contains("auch wenn ihre Verarbeitung bereits abgeschlossen ist", inbox);
        Assert.DoesNotContain("MitText", inbox);
        Assert.DoesNotContain("NochInArbeit", inbox);
        Assert.DoesNotContain("IndexFehler", inbox);
        Assert.DoesNotContain("BereitsGeprueft", inbox);
        Assert.DoesNotContain("Geloescht", inbox);

        var details = WebUtility.HtmlDecode(await client.GetStringAsync($"/Documents/{blank.Id}?inbox=no-text", Ct));
        Assert.Contains("Kein Text erkannt.", details);
        Assert.Contains("inbox=no-text", details);
        var textDetails = WebUtility.HtmlDecode(await client.GetStringAsync($"/Documents/{withText.Id}", Ct));
        Assert.DoesNotContain("Kein Text erkannt.", textDetails);
        var reviewedDetails = WebUtility.HtmlDecode(await client.GetStringAsync($"/Documents/{reviewed.Id}", Ct));
        Assert.Contains("Kein Text erkannt.", reviewedDetails);
    }

    [Fact]
    public async Task BeforeSetupOnlyTheWizardAndHealthCheckAreReachable()
    {
        await using var app = await WebApp.StartAsync(postgres);
        var client = app.Client();

        var health = await client.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("Healthy", await health.Content.ReadAsStringAsync(Ct));

        var start = await client.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.Equal("/Setup", start.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/monitor/status", Ct)).StatusCode);

        // Ohne Einrichtungscode nur die Code-Abfrage – keine Ordner, keine Modelle.
        var gate = await client.GetAsync("/Setup", Ct);
        Assert.Equal(HttpStatusCode.OK, gate.StatusCode);
        var gateHtml = WebUtility.HtmlDecode(await gate.Content.ReadAsStringAsync(Ct));
        Assert.Contains("Einrichtungscode", gateHtml);
        Assert.DoesNotContain(StubOllama.TextModel, gateHtml);
        var wrong = WebUtility.HtmlDecode(await client.GetStringAsync("/Setup?token=AAAA-BBBB-CCCC", Ct));
        Assert.Contains("nicht gültig", wrong);
        Assert.DoesNotContain(StubOllama.TextModel, wrong);

        // Der Code steht (nur für den Besitzer lesbar) im Datenordner; Schreibweise und Bindestriche spielen keine Rolle.
        var file = Path.Combine(app.DataRoot, SetupToken.FileName);
        Assert.Equal(app.SetupCode, File.ReadAllText(file).Trim());
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        var setup = await client.GetAsync("/Setup?token=" + app.SetupCode.Replace("-", "").ToLowerInvariant(), Ct);
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var html = WebUtility.HtmlDecode(await setup.Content.ReadAsStringAsync(Ct));
        Assert.Contains(StubOllama.TextModel, html); // Modellauswahl aus dem (Stub-)Ollama
        Assert.Contains("default-src 'self'", setup.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", setup.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("SAMEORIGIN", setup.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public async Task SetupCreatesTheAdministratorAppliesChoicesAndCannotBeRepeated()
    {
        await using var app = await WebApp.StartAsync(postgres);
        var client = app.Client();
        var archive = Path.Combine(app.DataRoot, "sources");
        var code = app.SetupCode;

        var response = await WebApp.PostFormAsync(client, "/Setup?token=" + code,
        [
            new("Input.DisplayName", "Erika Mustermann"), new("Input.UserName", "erika"),
            new("Input.Password", WebApp.Password), new("Input.ConfirmPassword", WebApp.Password),
            new("Input.SourceRoots", archive), new("Input.AiEnabled", "true"),
            new("Input.TextModel", StubOllama.TextModel), new("Input.EmbeddingModel", StubOllama.EmbeddingModel),
        ]);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);

        // Direkt angemeldet: Startseite mit Anzeigename.
        var home = await client.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Contains("Erika Mustermann", WebUtility.HtmlDecode(await home.Content.ReadAsStringAsync(Ct)));

        await using (var db = await app.DbAsync())
        {
            var user = await db.Users.SingleAsync(Ct);
            Assert.Equal("erika", user.UserName);
            var source = await db.Sources.SingleAsync(s => s.RootPath == archive, Ct);
            var scan = await db.Jobs.SingleAsync(j => j.Type == JobType.ScanSource && j.SourceId == source.Id, Ct);
            Assert.Equal(JobStatus.Pending, scan.Status);
        }
        var settings = await app.Services.GetRequiredService<SettingsService>().GetAsync(Ct);
        Assert.Equal((StubOllama.TextModel, StubOllama.EmbeddingModel), (settings.Ollama.ClassificationModel, settings.Ollama.EmbeddingModel));

        // Der Code ist verbraucht, die Datei gelöscht.
        Assert.Null(app.Services.GetRequiredService<SetupToken>().Current());
        Assert.False(File.Exists(Path.Combine(app.DataRoot, SetupToken.FileName)));

        // Der Assistent kann kein zweites Mal ausgeführt werden – auch nicht von einem anderen Browser.
        var other = app.Client();
        var again = await other.GetAsync("/Setup?token=" + code, Ct);
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/", again.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/monitor/status", Ct)).StatusCode);
    }

    [Fact]
    public async Task SetupWithoutTheCorrectCodeCreatesNoAdministrator()
    {
        await using var app = await WebApp.StartAsync(postgres);
        var client = app.Client();
        List<KeyValuePair<string, string>> Fields() =>
        [
            new("Input.DisplayName", "Eindringling"), new("Input.UserName", "mallory"),
            new("Input.Password", WebApp.Password), new("Input.ConfirmPassword", WebApp.Password), new("Input.AiEnabled", "false"),
        ];

        // Gültiges Antiforgery-Token, aber falscher bzw. fehlender Code.
        var wrong = await WebApp.PostFormAsync(client, "/Setup?token=AAAA-BBBB-CCCC", Fields(), formPath: "/Setup?token=" + app.SetupCode);
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("nicht gültig", WebUtility.HtmlDecode(await wrong.Content.ReadAsStringAsync(Ct)));
        var missing = await WebApp.PostFormAsync(client, "/Setup", Fields(), formPath: "/Setup?token=" + app.SetupCode);
        Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
        Assert.Contains("Einrichtungscode", WebUtility.HtmlDecode(await missing.Content.ReadAsStringAsync(Ct)));

        await using var db = await app.DbAsync();
        Assert.Equal(0, await db.Users.CountAsync(Ct));
        Assert.NotNull(app.SetupCode);
    }

    [Fact]
    public async Task ApiEnforcesAuthenticationRolesAndAntiforgery()
    {
        await using var app = await WebApp.StartAsync(postgres);
        await app.CreateUserAsync("admin", Roles.Admin);
        await app.CreateUserAsync("leser", Roles.Reader);
        var invoice = Encoding.UTF8.GetBytes(SampleDocuments.Invoice);

        var anonymous = app.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/monitor/status", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await WebApp.UploadAsync(anonymous, "rechnung.txt", invoice, null)).StatusCode);
        var page = await anonymous.GetAsync("/Documents", Ct);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Contains("/Account/Login?ReturnUrl=%2FDocuments", page.Headers.Location?.ToString());

        var reader = await app.SignInAsync("leser");
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/monitor/status", Ct)).StatusCode);
        // Protokolle enthalten Dateinamen und Pfade aller Dokumente: nur für Benutzer und Administratoren.
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/monitor/logs", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/monitor/logs/download", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await WebApp.UploadAsync(reader, "rechnung.txt", invoice, await WebApp.ApiTokenAsync(reader))).StatusCode);
        var settingsPage = await reader.GetAsync("/Settings/Users", Ct);
        Assert.Equal(HttpStatusCode.Redirect, settingsPage.StatusCode);
        Assert.Contains("/Account/AccessDenied", settingsPage.Headers.Location?.ToString());

        var admin = await app.SignInAsync("admin");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/monitor/logs", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await WebApp.UploadAsync(admin, "rechnung.txt", invoice, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await WebApp.UploadAsync(admin, "rechnung.txt", invoice, "gefaelscht")).StatusCode);
        var token = await WebApp.ApiTokenAsync(admin);

        var uploaded = await ReadUploadAsync(await WebApp.UploadAsync(admin, "rechnung.txt", invoice, token));
        Assert.Equal(("Imported", true), (uploaded.GetProperty("outcome").GetString(), uploaded.GetProperty("success").GetBoolean()));
        var id = uploaded.GetProperty("documentId").GetGuid();

        var duplicate = await ReadUploadAsync(await WebApp.UploadAsync(admin, "kopie.txt", invoice, token));
        Assert.Equal("Duplicate", duplicate.GetProperty("outcome").GetString());
        Assert.Equal(id, duplicate.GetProperty("documentId").GetGuid());

        // Getarnte Datei: Endung .pdf, Inhalt kein PDF.
        var disguised = await ReadUploadAsync(await WebApp.UploadAsync(admin, "rechnung.pdf", Encoding.UTF8.GetBytes("MZ – kein PDF"), token));
        Assert.Equal(("Rejected", false), (disguised.GetProperty("outcome").GetString(), disguised.GetProperty("success").GetBoolean()));

        var status = await admin.GetFromJsonAsync<JsonElement>($"/api/documents/{id}/status", Ct);
        Assert.Equal("Pending", status.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/documents/{Guid.NewGuid()}/status", Ct)).StatusCode);

        await using var db = await app.DbAsync();
        Assert.Contains(await db.AuditEvents.Select(a => a.Action).ToListAsync(Ct), a => a.Contains("upload", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.Type == JobType.Extract && j.DocumentId == id, Ct));
    }

    [Fact]
    public async Task RepeatedWrongPasswordsLockTheAccount()
    {
        await using var app = await WebApp.StartAsync(postgres);
        await app.CreateUserAsync("admin", Roles.Admin);
        var client = app.Client();

        for (var i = 0; i < 5; i++)
        {
            var wrong = await WebApp.PostFormAsync(client, "/Account/Login", [new("Input.UserName", "admin"), new("Input.Password", "falsch-" + i)]);
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        }
        var locked = await WebApp.PostFormAsync(client, "/Account/Login", [new("Input.UserName", "admin"), new("Input.Password", WebApp.Password)]);

        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        Assert.Contains("Zu viele Fehlversuche", WebUtility.HtmlDecode(await locked.Content.ReadAsStringAsync(Ct)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/monitor/status", Ct)).StatusCode);
        using var scope = app.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>().FindByNameAsync("admin");
        Assert.True(user!.LockoutEnd > DateTimeOffset.UtcNow.AddMinutes(4));
    }

    [Fact]
    public async Task FailedLoginsNeverRecordAnUnknownUserName()
    {
        await using var app = await WebApp.StartAsync(postgres);
        await app.CreateUserAsync("admin", Roles.Admin);
        var client = app.Client();

        // Typischer Fehler: Passwort ins Benutzerfeld getippt – darf weder im Audit noch im Protokoll landen.
        const string secret = "Mein-Geheimes-Passwort-77";
        Assert.Equal(HttpStatusCode.OK, (await WebApp.PostFormAsync(client, "/Account/Login", [new("Input.UserName", secret), new("Input.Password", "x")])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await WebApp.PostFormAsync(client, "/Account/Login", [new("Input.UserName", "admin"), new("Input.Password", "falsch")])).StatusCode);

        await using var db = await app.DbAsync();
        var failed = await db.AuditEvents.Where(a => a.Action == AuditActions.LoginFailed).OrderBy(a => a.Id).ToListAsync(Ct);
        Assert.Equal(2, failed.Count);
        Assert.Equal(("(unbekannter Benutzername)", null), (failed[0].UserName, failed[0].EntityId));
        Assert.Equal("admin", failed[1].UserName);
        Assert.NotNull(failed[1].EntityId);
        Assert.DoesNotContain(await db.AuditEvents.ToListAsync(Ct), a => $"{a.UserName}|{a.Details}|{a.EntityId}".Contains(secret, StringComparison.Ordinal));

        // Der Datenbank-Log-Sink schreibt asynchron: auf den Eintrag für den bekannten Benutzer warten, dann prüfen.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await db.Events.AnyAsync(e => e.Message.Contains("Fehlgeschlagene Anmeldung für admin"), Ct) && DateTime.UtcNow < deadline)
            await Task.Delay(200, Ct);
        Assert.True(await db.Events.AnyAsync(e => e.Message.Contains("Fehlgeschlagene Anmeldung für (unbekannter Benutzername)"), Ct));
        Assert.False(await db.Events.AnyAsync(e => e.Message.Contains(secret), Ct));
    }

    private static async Task<JsonElement> ReadUploadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var results = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return Assert.Single(results.EnumerateArray());
    }
}
