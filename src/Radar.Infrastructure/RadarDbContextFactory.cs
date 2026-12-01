using Amazon;
using Amazon.RDS.Util;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;
using Pgvector.Npgsql;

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

    /// <summary>The login the public API uses on RDS: IAM authentication, SELECT only (see DatabaseRoles).</summary>
    public const string ApiRole = "radar_api";

    /// <summary>How long the latest IAM token took to sign; null before the first. For the start-up log.</summary>
    public static long? LastTokenMilliseconds { get; private set; }

    public static DbContextOptions<RadarDbContext> Options(string connectionString)
    {
        var builder = new DbContextOptionsBuilder<RadarDbContext>();
        Configure(builder, connectionString);
        return builder.Options;
    }

    /// <summary>The same connection for batch work (the Loader): commands may run for minutes, not the 30 s
    /// default meant for API requests.</summary>
    public static string ForBatch(string connectionString)
    {
        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        csb.CommandTimeout = Math.Max(csb.CommandTimeout, 300);
        csb.GssEncryptionMode = GssEncryptionMode.Disable;
        return csb.ConnectionString;
    }

    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, string connectionString) =>
        builder.UseNpgsql(connectionString, o => o.UseVector()).UseSnakeCaseNamingConvention();

    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, NpgsqlDataSource dataSource) =>
        builder.UseNpgsql(dataSource, o => o.UseVector()).UseSnakeCaseNamingConvention();

    /// <summary>
    /// A data source that signs in with a short-lived RDS IAM token instead of a password. The token is
    /// signed locally from the process's AWS credentials (no network call) and refreshed every 10 minutes;
    /// it is valid for 15. The connection string carries host, port, database and user, never a secret.
    /// </summary>
    public static NpgsqlDataSource IamDataSource(string connectionString, string region)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        // Npgsql 10 tries Kerberos (GSS) encryption before TLS, and RDS here has no Kerberos. TLS is required either
        // way. It did not shorten the slow first connection on Lambda (5 to 6 s, see docs/benchmark.md).
        builder.ConnectionStringBuilder.GssEncryptionMode = GssEncryptionMode.Disable;
        // Npgsql replaces a connection after an hour, and a new one costs about 5 s here, so every instance answered one
        // request an hour in 6 s (30 Nov 2026). A token is checked at sign-in only, so an open connection outlives it.
        builder.ConnectionStringBuilder.ConnectionLifetime = 0;
        var endpoint = RegionEndpoint.GetBySystemName(region);
        builder.UsePeriodicPasswordProvider(
            async (settings, _) =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var token = await RDSAuthTokenGenerator.GenerateAuthTokenAsync(
                    endpoint, settings.Host!, settings.Port, settings.Username!);
                LastTokenMilliseconds = clock.ElapsedMilliseconds;
                return token;
            },
            TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5));
        builder.UseVector();
        return builder.Build();
    }
}
