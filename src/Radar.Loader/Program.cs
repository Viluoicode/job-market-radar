using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Radar.Infrastructure;
using Radar.Loader;

// Radar.Loader: copy the pipeline's latest published Gold snapshot into Postgres.
//   dotnet run --project src/Radar.Loader              load (skips a run that is already loaded)
//   dotnet run --project src/Radar.Loader -- --force   reload the same run
//   dotnet run --project src/Radar.Loader -- --dry-run read Gold and print counts, write nothing
var force = args.Contains("--force");
var dryRun = args.Contains("--dry-run");

var builder = Host.CreateApplicationBuilder(args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray());
var gold = builder.Configuration.GetSection("Gold").Get<GoldOptions>() ?? new GoldOptions();
var connection = builder.Configuration.GetConnectionString("Radar") ?? Database.LocalDevelopment;
builder.Services.AddSingleton(gold);
builder.Services.AddSingleton<IGoldSource, AwsGoldSource>();
builder.Services.AddDbContext<RadarDbContext>(o => Database.Configure(o, connection));
builder.Services.AddScoped<PostgresLoader>();
using var host = builder.Build();

var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Radar.Loader");
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
try
{
    var source = host.Services.GetRequiredService<IGoldSource>();
    var publication = await source.ReadPublicationAsync(cancel.Token);

    using var scope = host.Services.CreateScope();
    var loader = scope.ServiceProvider.GetRequiredService<PostgresLoader>();
    if (!dryRun)
    {
        await scope.ServiceProvider.GetRequiredService<RadarDbContext>().Database.MigrateAsync(cancel.Token);
        // Decide from the marker alone, before any Athena query: a retry of a loaded run costs seconds.
        if (await loader.SkipReasonAsync(publication, force, cancel.Token) is { } reason)
        {
            log.LogInformation("Nothing to do: {Reason}. Use --force to reload.", reason);
            return 0;
        }
    }

    var snapshot = await source.ReadTablesAsync(publication, cancel.Token);
    log.LogInformation("Gold {Date}: {Jobs} jobs, {Skills} skill-demand rows, {Roles} role-demand rows",
        snapshot.Publication.SnapshotDate, snapshot.Jobs.Count, snapshot.SkillDemand.Count, snapshot.RoleDemand.Count);
    if (dryRun)
    {
        log.LogInformation("Fingerprint {Fingerprint} (equal fingerprints = identical data)", snapshot.Fingerprint());
        return 0;
    }

    var result = await loader.LoadAsync(snapshot, force, cancel.Token);
    if (result.Skipped)
        log.LogInformation("Nothing to do: {Reason}. Use --force to reload.", result.Reason);
    else
        log.LogInformation("Jobs: {Inserted} new, {Updated} updated, {Unchanged} unchanged, {Deactivated} no longer listed. " +
                           "{JobSkills} job-skill links, {Trends} trend rows, {Roles} role rows",
            result.Inserted, result.Updated, result.Unchanged, result.Deactivated, result.JobSkills, result.TrendRows,
            result.RoleRows);
    return 0;
}
catch (GoldUnavailableException ex)
{
    log.LogError("Gold is not loadable: {Message}", ex.Message);
    return 2;
}
