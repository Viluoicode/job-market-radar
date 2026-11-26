using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Radar.Infrastructure;

/// <summary>Lets <c>dotnet ef</c> build the model without starting the API.</summary>
public class RadarDbContextFactory : IDesignTimeDbContextFactory<RadarDbContext>
{
    public RadarDbContext CreateDbContext(string[] args) => new(Database.Options(
        Environment.GetEnvironmentVariable("ConnectionStrings__Radar") ?? Database.LocalDevelopment));
}

public static class Database
{
    /// <summary>The docker-compose database. Development only; never used outside localhost.</summary>
    public const string LocalDevelopment = "Host=localhost;Port=5432;Database=radar;Username=radar;Password=radar";

    public static DbContextOptions<RadarDbContext> Options(string connectionString)
    {
        var builder = new DbContextOptionsBuilder<RadarDbContext>();
        Configure(builder, connectionString);
        return builder.Options;
    }

    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, string connectionString) =>
        builder.UseNpgsql(connectionString, o => o.UseVector()).UseSnakeCaseNamingConvention();
}
