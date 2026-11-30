using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Radar.Infrastructure;

namespace Radar.Api.Services;

/// <summary>
/// Runs one match while the function starts. Lambda gives the start phase more CPU than requests get, so compiling
/// EF Core's model and queries, signing in to Postgres and loading the skill regexes costs far less here than in the
/// first visitor's request (12 s there, 30 Nov 2026). It must stay well under Lambda's 10 s start limit, and a
/// failure only means a slower first request. Each step's time is logged: on AWS the steps before the first query
/// took 6 s, against 1.5 s on a laptop.
/// </summary>
public static class WarmUp
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(7);

    public static async Task RunAsync(IServiceProvider services, ILogger log)
    {
        var clock = Stopwatch.StartNew();
        var steps = new List<string>();
        void Step(string name) => steps.Add($"{name} at {clock.ElapsedMilliseconds} ms");
        try
        {
            using var limit = new CancellationTokenSource(Limit);
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RadarDbContext>();
            Step("context");
            _ = db.Model;
            Step("model");
            await db.Database.OpenConnectionAsync(limit.Token);
            Step($"connection (IAM token {Database.LastTokenMilliseconds} ms)");
            await db.LoadRuns.Select(r => r.PipelineRunId).OrderBy(r => r).FirstOrDefaultAsync(limit.Token);
            Step("first query");
            var vector = new float[RadarDbContext.EmbeddingDimensions];
            vector[0] = 1;   // any direction: the result is thrown away
            await scope.ServiceProvider.GetRequiredService<CvMatchService>()
                .MatchAsync(new CvMatchRequest("Python and SQL", vector), limit.Token);
            Step("match");
            log.LogInformation("Warm-up: {Steps}", string.Join(", ", steps));
        }
        catch (Exception ex)
        {
            log.LogWarning("Warm-up stopped after {Milliseconds} ms ({Steps}): {Error}", clock.ElapsedMilliseconds,
                string.Join(", ", steps), ex.Message);
        }
    }
}
