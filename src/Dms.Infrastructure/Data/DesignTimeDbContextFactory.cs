using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace Dms.Infrastructure.Data;

/// <summary>Nur für <c>dotnet ef migrations …</c>: erzeugt den Kontext ohne Anwendungshost.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<DmsDbContext>
{
    public DmsDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Dms")
            ?? "Host=localhost;Port=5432;Database=dms;Username=dms;Password=dms";
        var dataSource = new NpgsqlDataSourceBuilder(connectionString).Build();
        var options = new DbContextOptionsBuilder<DmsDbContext>();
        DependencyInjection.ConfigureDbContext(options, dataSource);
        return new DmsDbContext(options.Options);
    }
}
