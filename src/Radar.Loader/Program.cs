using System.Net;
using Amazon.Lambda.Core;
using Amazon.Lambda.RuntimeSupport;
using Amazon.Lambda.S3Events;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.S3;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Radar.Infrastructure;
using Radar.Loader;

// Radar.Loader: copy the pipeline's latest published Gold snapshot into Postgres.
//   dotnet run --project src/Radar.Loader                          load (skips a run that is already loaded)
//   dotnet run --project src/Radar.Loader -- --force               reload the same run
//   dotnet run --project src/Radar.Loader -- --dry-run             read Gold and print counts, write nothing
//   dotnet run --project src/Radar.Loader -- --export-to file.gz   read Gold, write a snapshot file
//   dotnet run --project src/Radar.Loader -- --load-from file.gz   load a snapshot file
// On AWS Lambda, RADAR_HANDLER=export or load selects the function (see ADR 002).
// Embeddings__Enabled=true also embeds new postings with Bedrock (needs AWS credentials allowed to invoke it).
var force = args.Contains("--force");
var dryRun = args.Contains("--dry-run");
var exportTo = ArgumentAfter("--export-to");
var loadFrom = ArgumentAfter("--load-from");

var builder = Host.CreateApplicationBuilder(args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)
                                                            && a != exportTo && a != loadFrom).ToArray());
var gold = builder.Configuration.GetSection("Gold").Get<GoldOptions>() ?? new GoldOptions();
var connection = Database.ForBatch(builder.Configuration.GetConnectionString("Radar") ?? Database.LocalDevelopment);
builder.Services.AddSingleton(gold);
builder.Services.AddSingleton<IGoldSource, AwsGoldSource>();
builder.Services.AddDbContext<RadarDbContext>(o => Database.Configure(o, connection));
builder.Services.AddScoped<PostgresLoader>();
builder.Services.AddSingleton<LoaderJobs>();
// Embeddings (Bedrock) on the export function, or locally with Embeddings__Enabled=true.
if (builder.Configuration.GetValue("Embeddings:Enabled", false))
{
    builder.Services.AddSingleton<IEmbeddingClient>(_ => new BedrockEmbeddingClient(gold.Region));
    builder.Services.AddSingleton(sp => new JobEmbedder(sp.GetRequiredService<IEmbeddingClient>(),
        sp.GetRequiredService<ILogger<JobEmbedder>>()));
}
using var host = builder.Build();

var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Radar.Loader");
var jobs = host.Services.GetRequiredService<LoaderJobs>();

var handler = Environment.GetEnvironmentVariable("RADAR_HANDLER");
if (handler is not null && Environment.GetEnvironmentVariable("AWS_LAMBDA_RUNTIME_API") is not null)
{
    var bucket = builder.Configuration["Snapshots:Bucket"]
                 ?? throw new InvalidOperationException("Snapshots:Bucket is not set (env Snapshots__Bucket).");
    // The function's own credentials: the reader role is only for the pipeline's data.
    using var s3 = new AmazonS3Client(Amazon.RegionEndpoint.GetBySystemName(gold.Region));
    var store = new SnapshotStore(s3, bucket);
    var serializer = new DefaultLambdaJsonSerializer();
    switch (handler)
    {
        case "export":
            await LambdaBootstrapBuilder.Create<ExportRequest, ExportResult>(
                (request, context) => jobs.ExportAsync(store, request?.Force ?? false, Deadline(context)),
                serializer).Build().RunAsync();
            break;
        case "load":
            await LambdaBootstrapBuilder.Create<S3Event, LoadSummary[]>(async (s3Event, context) =>
                {
                    var ct = Deadline(context);
                    var results = new List<LoadSummary>();
                    foreach (var record in s3Event.Records)
                    {
                        // Event keys are URL-encoded ("run_id%3D...").
                        var key = WebUtility.UrlDecode(record.S3.Object.Key);
                        var snapshot = await store.GetAsync(key, ct);
                        var embeddings = await store.GetEmbeddingsAsync(SnapshotStore.RunIdOf(key), ct);
                        results.Add(await jobs.LoadAsync(snapshot, embeddings, force: false, ct));
                    }
                    return results.ToArray();
                }, serializer).Build().RunAsync();
            break;
        default:
            throw new InvalidOperationException($"Unknown RADAR_HANDLER '{handler}' (export or load).");
    }
    return 0;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
try
{
    if (loadFrom is not null)
    {
        await using var file = File.OpenRead(loadFrom);
        await jobs.LoadAsync(await GoldSnapshotFile.ReadAsync(file, cancel.Token), null, force, cancel.Token);
    }
    else if (exportTo is not null)
    {
        var source = host.Services.GetRequiredService<IGoldSource>();
        var snapshot = await jobs.ReadTablesAsync(await source.ReadPublicationAsync(cancel.Token), cancel.Token);
        await using var file = File.Create(exportTo);
        await GoldSnapshotFile.WriteAsync(snapshot, file, cancel.Token);
        log.LogInformation("Wrote {File}, fingerprint {Fingerprint}", exportTo, snapshot.Fingerprint());
    }
    else
    {
        await jobs.RunDirectAsync(force, dryRun, cancel.Token);
    }
    return 0;
}
catch (GoldUnavailableException ex)
{
    log.LogError("Gold is not loadable: {Message}", ex.Message);
    return 2;
}

string? ArgumentAfter(string flag)
{
    var i = Array.IndexOf(args, flag);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

// Stop a little before Lambda would kill the function, so the transaction rolls back cleanly.
static CancellationToken Deadline(ILambdaContext context) =>
    new CancellationTokenSource(context.RemainingTime - TimeSpan.FromSeconds(10)).Token;

/// <summary>Input of the export function. The schedule sends {}; a manual run can send {"force": true}.</summary>
public sealed record ExportRequest(bool Force);
