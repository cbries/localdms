using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Logging;
using Dms.Infrastructure.Monitoring;
using Dms.Infrastructure.Ocr;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Search;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Dms.Infrastructure.Tax;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dms.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "Dms";

    /// <summary>Registriert Datenzugriff, Verarbeitung, KI, Suche und Exporte. <paramref name="role"/> ist „web“ oder „worker“.</summary>
    public static IServiceCollection AddDmsInfrastructure(this IServiceCollection services, IConfiguration configuration, string role)
    {
        services.AddOptions<StorageOptions>().Bind(configuration.GetSection(StorageOptions.Section));
        services.TryAddSingleton(TimeProvider.System);

        var connectionString = BuildConnectionString(configuration, role);
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(connectionString) { Name = "dms-" + role }.Build());
        services.AddDbContextFactory<DmsDbContext>((sp, options) => ConfigureDbContext(options, sp.GetRequiredService<NpgsqlDataSource>()));

        services.AddHttpClient(OllamaClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<FileStore>();
        services.AddSingleton<DocumentFiles>();
        services.AddSingleton<ProcessRunner>();
        services.AddSingleton<ToolCatalog>();
        services.AddSingleton<OcrService>();
        services.AddSingleton<LibreOfficeConverter>();
        services.AddSingleton<ThumbnailService>();
        services.AddSingleton<IDocumentExtractor, PdfTextExtractor>();
        services.AddSingleton<IDocumentExtractor, OpenXmlExtractor>();
        services.AddSingleton<IDocumentExtractor, OdfExtractor>();
        services.AddSingleton<IDocumentExtractor, EmailExtractor>();
        services.AddSingleton<IDocumentExtractor, PlainTextExtractor>();
        services.AddSingleton<ExtractorRegistry>();

        services.AddSingleton<SettingsService>();
        services.AddSingleton<Notifier>();
        services.AddSingleton<JobQueue>();
        services.AddSingleton<DocumentIndexer>();
        services.AddSingleton<DocumentImporter>();
        services.AddSingleton<SourceScanner>();
        services.AddSingleton<DocumentCommands>();
        services.AddSingleton<SourceManager>();

        services.AddSingleton<OllamaClient>();
        services.AddSingleton<ModelResolver>();
        services.AddSingleton<ClassificationService>();
        services.AddSingleton<EmbeddingService>();
        services.AddSingleton<AssistantService>();

        services.AddSingleton<SearchService>();
        services.AddSingleton<TaxExportService>();
        services.TryAddSingleton<IAuditActorAccessor, SystemAuditActorAccessor>();
        services.AddSingleton<AuditService>();
        services.AddSingleton<MetricsCollector>();
        services.AddSingleton<DbInitializer>();

        services.AddSingleton<IJobHandler, ScanSourceHandler>();
        services.AddSingleton<IJobHandler, ImportHandler>();
        services.AddSingleton<IJobHandler, ExtractHandler>();
        services.AddSingleton<IJobHandler, ThumbnailHandler>();
        services.AddSingleton<IJobHandler, ClassifyHandler>();
        services.AddSingleton<IJobHandler, EmbedHandler>();
        services.AddSingleton<JobExecutor>();
        return services;
    }

    /// <summary>Protokolle zusätzlich in der Datenbank speichern (Anzeige unter „Protokolle“).</summary>
    public static ILoggingBuilder AddDmsDatabaseLogging(this ILoggingBuilder logging, IConfiguration configuration, string role)
    {
        logging.Services.AddSingleton<ILoggerProvider>(_ => new DbLoggerProvider(configuration, role));
        return logging;
    }

    public static void ConfigureDbContext(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, npgsql => npgsql.MigrationsHistoryTable(DbInitializer.MigrationsHistoryTable))
            .UseSnakeCaseNamingConvention();

    private static string BuildConnectionString(IConfiguration configuration, string role)
    {
        var configured = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException($"Die Verbindungszeichenfolge \"ConnectionStrings:{ConnectionStringName}\" fehlt (Umgebungsvariable ConnectionStrings__{ConnectionStringName}).");
        var builder = new NpgsqlConnectionStringBuilder(configured);
        if (string.IsNullOrEmpty(builder.ApplicationName)) builder.ApplicationName = "dms-" + role;
        if (!configured.Contains("Command Timeout", StringComparison.OrdinalIgnoreCase) && !configured.Contains("CommandTimeout", StringComparison.OrdinalIgnoreCase))
            builder.CommandTimeout = 120;
        return builder.ConnectionString;
    }
}
