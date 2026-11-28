using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Radar.Infrastructure;

namespace Radar.Loader;

public sealed record ExportResult(string RunId, string Status, string? Key, int Jobs);

public sealed record LoadSummary(string RunId, bool Skipped, string Reason, int Inserted, int Updated, int Unchanged,
    int Deactivated);

/// <summary>
/// The Loader's three ways to run, shared by the command line and the two AWS Lambda functions:
/// <list type="bullet">
/// <item><b>direct</b> (local): read Gold and write Postgres in one process;</item>
/// <item><b>export</b> (Lambda outside the VPC): read Gold, write one snapshot file to S3;</item>
/// <item><b>load</b> (Lambda inside the VPC): read that file, write Postgres.</item>
/// </list>
/// Export and load are split because Athena and STS are public AWS APIs while the database is private: one
/// function in the VPC would need a NAT gateway or paid interface endpoints (see ADR 002).
/// </summary>
public sealed class LoaderJobs(IServiceProvider services, IGoldSource source, ILogger<LoaderJobs> log)
{
    public async Task<LoadSummary?> RunDirectAsync(bool force, bool dryRun, CancellationToken ct)
    {
        var publication = await source.ReadPublicationAsync(ct);
        if (!dryRun)
        {
            using var scope = services.CreateScope();
            await PrepareDatabaseAsync(scope, ct);
            // Decide from the marker alone, before any Athena query: a retry of a loaded run costs seconds.
            if (await scope.ServiceProvider.GetRequiredService<PostgresLoader>().SkipReasonAsync(publication, force, ct)
                is { } reason)
            {
                log.LogInformation("Nothing to do: {Reason}. Use --force to reload.", reason);
                return new LoadSummary(publication.RunId, true, reason, 0, 0, 0, 0);
            }
        }

        var snapshot = await ReadTablesAsync(publication, ct);
        if (dryRun)
        {
            log.LogInformation("Fingerprint {Fingerprint} (equal fingerprints = identical data)", snapshot.Fingerprint());
            return null;
        }
        return await LoadAsync(snapshot, force, ct);
    }

    /// <summary>Export the latest publication to S3 unless that run is already there.</summary>
    public async Task<ExportResult> ExportAsync(SnapshotStore store, bool force, CancellationToken ct)
    {
        var publication = await source.ReadPublicationAsync(ct);
        if (!force && await store.ExistsAsync(publication.RunId, ct))
        {
            log.LogInformation("Run {Run} is already exported", publication.RunId);
            return new ExportResult(publication.RunId, "already exported", SnapshotStore.Key(publication.RunId), 0);
        }
        var snapshot = await ReadTablesAsync(publication, ct);
        var key = await store.PutAsync(snapshot, ct);
        log.LogInformation("Exported {Run} to {Key}, fingerprint {Fingerprint}", publication.RunId, key,
            snapshot.Fingerprint());
        return new ExportResult(publication.RunId, "exported", key, snapshot.Jobs.Count);
    }

    public async Task<GoldSnapshot> ReadTablesAsync(GoldPublication publication, CancellationToken ct)
    {
        var snapshot = await source.ReadTablesAsync(publication, ct);
        log.LogInformation("Gold {Date}: {Jobs} jobs, {Skills} skill-demand rows, {Roles} role-demand rows",
            snapshot.Publication.SnapshotDate, snapshot.Jobs.Count, snapshot.SkillDemand.Count, snapshot.RoleDemand.Count);
        return snapshot;
    }

    /// <summary>Migrate, make sure the API's read-only role exists, then load.</summary>
    public async Task<LoadSummary> LoadAsync(GoldSnapshot snapshot, bool force, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        await PrepareDatabaseAsync(scope, ct);
        var result = await scope.ServiceProvider.GetRequiredService<PostgresLoader>().LoadAsync(snapshot, force, ct);
        if (result.Skipped)
            log.LogInformation("Nothing to do: {Reason}. Use --force to reload.", result.Reason);
        else
            log.LogInformation("Jobs: {Inserted} new, {Updated} updated, {Unchanged} unchanged, {Deactivated} no longer " +
                               "listed. {JobSkills} job-skill links, {Trends} trend rows, {Roles} role rows",
                result.Inserted, result.Updated, result.Unchanged, result.Deactivated, result.JobSkills,
                result.TrendRows, result.RoleRows);
        return new LoadSummary(snapshot.Publication.RunId, result.Skipped, result.Reason, result.Inserted,
            result.Updated, result.Unchanged, result.Deactivated);
    }

    private static async Task PrepareDatabaseAsync(IServiceScope scope, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
        await db.Database.MigrateAsync(ct);
        await DatabaseRoles.EnsureAsync(db, ct);
    }
}
