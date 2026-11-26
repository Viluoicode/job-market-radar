using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Radar.Domain;
using Radar.Infrastructure;
using Radar.Loader;
using Testcontainers.PostgreSql;

namespace Radar.Tests;

/// <summary>Skips the test when no Docker daemon answers, so the unit tests still run anywhere.</summary>
public sealed class DockerFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Available = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("docker", "info --format {{.ServerVersion}}")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            return p.WaitForExit(15000) && p.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    });

    public DockerFactAttribute()
    {
        if (!Available.Value) Skip = "Docker is not running";
    }
}

/// <summary>One pgvector container per test run; each test gets its own migrated database.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private int _next;

    public async Task InitializeAsync()
    {
        if (new DockerFactAttribute().Skip is not null) return;
        _container = new PostgreSqlBuilder("pgvector/pgvector:0.8.0-pg16").Build();
        await _container.StartAsync();
    }

    public async Task<string> NewDatabaseAsync()
    {
        var name = $"radar_test_{Interlocked.Increment(ref _next)}";
        await using (var admin = new NpgsqlConnection(_container!.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await cmd.ExecuteNonQueryAsync();
        }
        var connection = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ToString();
        await using var db = new RadarDbContext(Database.Options(connection));
        await db.Database.MigrateAsync();
        return connection;
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

/// <summary>Small, realistic Gold snapshots built in code.</summary>
public static class Gold
{
    public static GoldPublication Publication(string run, DateOnly day) => new(run, day,
        new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
        new Dictionary<string, string> { ["fact_job_posting"] = "1", ["job_detail"] = "2", ["skill_demand"] = "3",
                                         ["demand_by_role"] = "4" });

    public static GoldJob Job(string id, string title, string role, string[] skills, string description = "text",
        decimal? salaryMin = null, decimal? salaryMax = null, bool? remote = null, DateOnly? seen = null) =>
        new(id, "greenhouse", "board", title, "Acme " + id, "Remote", remote, $"https://jobs.example/{id}", null,
            new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset((seen ?? new DateOnly(2026, 11, 26)).ToDateTime(new TimeOnly(6, 0)), TimeSpan.Zero),
            role, JobLevels.FromTitle(title), description, skills, salaryMin, salaryMax,
            salaryMin is null ? null : "USD", salaryMin is null ? null : "year", salaryMin is null ? null : true);

    /// <summary>Skill demand computed from the jobs, as the pipeline does (all-postings scope + each role).</summary>
    public static GoldSnapshot Snapshot(string run, DateOnly day, params GoldJob[] jobs)
    {
        var scopes = new[] { (Role: (string?)null, Jobs: jobs) }
            .Concat(jobs.GroupBy(j => j.Role).Where(g => g.Key is not null).Select(g => ((string?)g.Key, g.ToArray())));
        var demand = scopes.SelectMany(s => s.Item2.SelectMany(j => j.Skills).GroupBy(k => k)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select((g, i) => new GoldSkillDemand(day, s.Item1, g.Key, "language", i + 1, g.Count(), g.Count(),
                    s.Item2.Length, Math.Round(100m * g.Count() / s.Item2.Length, 1))))
            .ToList();
        var roles = jobs.Where(j => j.Role is not null).GroupBy(j => j.Role!)
            .Select(g => new GoldRoleDemand(day, g.Key, g.Count())).ToList();
        return new GoldSnapshot(Publication(run, day), jobs, demand, roles);
    }
}
