using System.Diagnostics;
using Radar.Infrastructure;

namespace Radar.Api.Services;

/// <summary>
/// Runs one match while the function starts. Lambda gives the start phase more CPU than requests get, so compiling
/// EF Core's model and queries, signing in to Postgres and loading the skill regexes costs far less here than in the
/// first visitor's request (12 s there, 30 Nov 2026). It must stay well under Lambda's 10 s start limit, and a
/// failure only means a slower first request.
/// </summary>
public static class WarmUp
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(7);

    public static async Task RunAsync(IServiceProvider services, ILogger log)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var limit = new CancellationTokenSource(Limit);
            using var scope = services.CreateScope();
            var vector = new float[RadarDbContext.EmbeddingDimensions];
            vector[0] = 1;   // any direction: the result is thrown away
            await scope.ServiceProvider.GetRequiredService<CvMatchService>()
                .MatchAsync(new CvMatchRequest("Python and SQL", vector), limit.Token);
            log.LogInformation("Warm-up took {Milliseconds} ms", clock.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            log.LogWarning("Warm-up stopped after {Milliseconds} ms: {Error}", clock.ElapsedMilliseconds, ex.Message);
        }
    }
}
