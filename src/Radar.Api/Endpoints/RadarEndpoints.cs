using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Radar.Api.Services;
using Radar.Domain;
using Radar.Infrastructure;

namespace Radar.Api.Endpoints;

public static class RadarEndpoints
{
    public static void MapRadar(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/roles", async (Roles roles, CancellationToken ct) => TypedResults.Ok(await roles.AllAsync(ct)))
            .WithSummary("Role families known to the loaded data");

        api.MapGet("/trends", GetTrends)
            .WithSummary("Top skills of the latest day and their weekly share")
            .WithDescription("role: role family, slug or prefix (empty = all postings). weeks 1-26, top 1-50.");

        api.MapGet("/trends/salary", GetSalary)
            .WithSummary("Published annual pay by title level, with coverage");

        api.MapGet("/jobs", GetJobs)
            .WithSummary("Search active postings")
            .WithDescription("q: web-search syntax (\"data engineer\" -senior). Filters: role, remote, level, skill.");

        app.MapGet("/health", GetHealth).WithSummary("Liveness plus the latest load");
    }

    private static async Task<Results<Ok<TrendsResponse>, ProblemHttpResult>> GetTrends(
        Roles roles, TrendService trends, ResponseCache cache, HttpResponse response, CancellationToken ct,
        string? role = null, int weeks = 8, int top = 20)
    {
        if (weeks is < 1 or > 26 || top is < 1 or > 50)
            return TypedResults.Problem("weeks must be 1-26 and top 1-50", statusCode: 400);
        var match = await roles.ResolveAsync(role, ct);
        if (!match.Valid) return TypedResults.Problem(match.Error, statusCode: 400);
        var (value, hit) = await cache.GetOrCreateAsync($"trends:{match.Role}:{weeks}:{top}",
            c => trends.GetAsync(match.Role, weeks, top, c), ct);
        response.Headers["X-Cache"] = hit ? "HIT" : "MISS";
        return TypedResults.Ok(value);
    }

    private static async Task<Results<Ok<SalaryResponse>, ProblemHttpResult>> GetSalary(
        Roles roles, SalaryService salary, ResponseCache cache, HttpResponse response, CancellationToken ct,
        string? role = null, string currency = "USD")
    {
        if (currency.Length != 3 || !currency.All(char.IsAsciiLetter))
            return TypedResults.Problem("currency must be an ISO code such as USD", statusCode: 400);
        var match = await roles.ResolveAsync(role, ct);
        if (!match.Valid) return TypedResults.Problem(match.Error, statusCode: 400);
        var code = currency.ToUpperInvariant();
        var (value, hit) = await cache.GetOrCreateAsync($"salary:{match.Role}:{code}",
            c => salary.GetAsync(match.Role, code, c), ct);
        response.Headers["X-Cache"] = hit ? "HIT" : "MISS";
        return TypedResults.Ok(value);
    }

    private static async Task<Results<Ok<JobPage>, ProblemHttpResult>> GetJobs(
        Roles roles, JobSearchService search, CancellationToken ct,
        string? q = null, string? role = null, bool? remote = null, JobLevel? level = null, string? skill = null,
        int page = 1, int pageSize = 20)
    {
        if (page < 1 || pageSize is < 1 or > JobSearchService.MaxPageSize)
            return TypedResults.Problem($"page >= 1 and pageSize 1-{JobSearchService.MaxPageSize}", statusCode: 400);
        if (q is { Length: > 200 }) return TypedResults.Problem("q is limited to 200 characters", statusCode: 400);
        var match = await roles.ResolveAsync(role, ct);
        if (!match.Valid) return TypedResults.Problem(match.Error, statusCode: 400);
        return TypedResults.Ok(await search.SearchAsync(new JobQuery(q, match.Role, remote, level, skill, page, pageSize), ct));
    }

    public sealed record HealthResponse(string Status, string? LoadedRun, DateOnly? SnapshotDate, DateTimeOffset? LoadedAt,
        int ActiveJobs);

    private static async Task<Results<Ok<HealthResponse>, ProblemHttpResult>> GetHealth(RadarDbContext db,
        CancellationToken ct)
    {
        try
        {
            var last = await db.LoadRuns.OrderByDescending(r => r.LoadedAt).FirstOrDefaultAsync(ct);
            var active = await db.Jobs.CountAsync(j => j.IsActive, ct);
            return TypedResults.Ok(new HealthResponse(last is null ? "empty" : "ok", last?.PipelineRunId,
                last?.SnapshotDate, last?.LoadedAt, active));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TypedResults.Problem("database unavailable", statusCode: 503);
        }
    }
}
