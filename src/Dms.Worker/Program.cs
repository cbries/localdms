using Dms.Infrastructure;
using Dms.Infrastructure.Settings;
using Dms.Worker.Services;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddDmsDefaults();

builder.Services.Configure<HostOptions>(options =>
{
    // Laufende Jobs werden beim Beenden abgebrochen und zur Fortsetzung freigegeben; das dauert nur wenige Sekunden.
    options.ShutdownTimeout = TimeSpan.FromSeconds(45);
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
});
builder.Logging.AddDmsDatabaseLogging(builder.Configuration, "worker");

builder.Services.AddDmsInfrastructure(builder.Configuration, "worker");
builder.Services.AddSingleton<WorkerIdentity>();
builder.Services.AddSingleton<StartupGate>();
builder.Services.AddSingleton<WorkerSignals>();
builder.Services.AddHostedService<BootstrapService>();
builder.Services.AddHostedService<NotificationListener>();
builder.Services.AddHostedService<JobDispatcher>();
builder.Services.AddHostedService<SourceWatcherService>();
builder.Services.AddHostedService<ScanScheduler>();
builder.Services.AddHostedService<MaintenanceService>();
builder.Services.AddHostedService<MetricsPublisher>();

await builder.Build().RunAsync();
