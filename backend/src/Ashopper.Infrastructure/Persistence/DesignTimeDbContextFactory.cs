using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Ashopper.Infrastructure.Persistence;

/// <summary>
/// Used only by `dotnet ef` (migrations). Adding a migration never connects; `database update`
/// uses ASHOPPER_SQL or the local docker-compose database.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ASHOPPER_SQL")
            ?? "Host=localhost;Port=5432;Database=ashopper;Username=ashopper;Password=ashopper_dev";
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);
    }
}
