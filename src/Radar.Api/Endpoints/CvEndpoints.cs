using System.Globalization;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Amazon.Runtime;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Radar.Api.Services;
using Radar.Domain;

namespace Radar.Api.Endpoints;

public static class CvEndpoints
{
    public const string RateLimit = "cv";
    public const int RequestsPerMinute = 10;

    /// <summary>
    /// Every upload costs a model call, so each instance answers at most <see cref="RequestsPerMinute"/>. This
    /// slows abuse down; the spending cap is <see cref="ICvBudget"/>, which every instance shares.
    /// </summary>
    public static void AddCvRateLimit(this IServiceCollection services) => services.AddRateLimiter(o =>
    {
        o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        o.AddFixedWindowLimiter(RateLimit, w =>
        {
            w.PermitLimit = RequestsPerMinute;
            w.Window = TimeSpan.FromMinutes(1);
        });
        o.OnRejected = async (context, ct) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after))
                context.HttpContext.Response.Headers.RetryAfter =
                    ((int)Math.Ceiling(after.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            await TypedResults.Problem("Too many CVs at the moment. Try again in a minute.", statusCode: 429)
                .ExecuteAsync(context.HttpContext);
        };
    });

    /// <summary>The public CV upload. Runs where Bedrock is reachable (the CV function, or locally).</summary>
    public static void MapCv(this IEndpointRouteBuilder app)
    {
        app.MapCvStatus();
        app.MapPost("/api/cv/match", MatchCv)
            .RequireRateLimiting(RateLimit)
            .WithSummary("Match a PDF CV against open postings")
            .WithDescription("Body: the PDF itself (Content-Type: application/pdf, at most 2 MB). The file is read in " +
                             "memory; its latest job title and skills (its text, when no title is recognised) go to Amazon " +
                             "Bedrock for an embedding. Neither the file nor the text is stored.");
    }

    /// <summary>Costs nothing and counts nothing: the CV page calls it on opening, so the function has started
    /// by the time a file is chosen.</summary>
    public static void MapCvStatus(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/cv/status", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(new { status = "ok" });
        }).WithSummary("Wakes the CV function");

    /// <summary>The database half, called by the CV function through Lambda Invoke. Not routed by CloudFront.</summary>
    public static void MapInternalCv(this IEndpointRouteBuilder app)
    {
        app.MapPost(LambdaCvMatcher.SkillsPath, async (CvSkillsRequest request, CvMatchService service, CancellationToken ct) =>
                TypedResults.Ok(await service.SkillsAsync(request.Text, ct)))
            .ExcludeFromDescription();
        app.MapPost(LambdaCvMatcher.Path, async (CvMatchRequest request, CvMatchService service, CancellationToken ct) =>
                TypedResults.Ok(await service.MatchAsync(request, ct)))
            .ExcludeFromDescription();
    }

    private static async Task<Results<Ok<CvMatchResponse>, ProblemHttpResult>> MatchCv(HttpRequest request,
        HttpResponse response, CvEmbedder embedder, ICvMatcher matcher, ICvBudget budget, IMemoryCache cache, ILoggerFactory logs,
        CancellationToken ct, bool? remote = null, JobLevel? level = null, double? years = null, string? country = null)
    {
        if (years is < 0 or > 60) return TypedResults.Problem("years must be 0-60", statusCode: 400);
        if (country is { Length: > 0 } && !CvProfileReader.Countries.Contains(country))
            return TypedResults.Problem("Unknown country.", statusCode: 400);
        response.Headers.CacheControl = "no-store";
        if (request.ContentType?.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase) != true)
            return TypedResults.Problem("Send the PDF itself with Content-Type: application/pdf.", statusCode: 415);
        if (request.ContentLength > CvText.MaxBytes)
            return TypedResults.Problem("The CV is larger than 2 MB.", statusCode: 413);

        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, ct);
        if (body.Length > CvText.MaxBytes)
            return TypedResults.Problem("The CV is larger than 2 MB.", statusCode: 413);
        var pdf = body.ToArray();

        // The same file again (a refresh, a changed level) needs no second model call. The key is a hash; the file
        // and its text are not kept, only what was derived from them.
        var key = $"cv:{Convert.ToHexString(SHA256.HashData(pdf))}";
        if (cache.TryGetValue(key, out CvReading? seen) && seen is not null)
            return TypedResults.Ok(await MatchAsync(seen));

        string text;
        try
        {
            text = CvText.Extract(pdf);
        }
        catch (CvRejectedException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: 400);
        }

        var profile = CvProfileReader.Read(text, DateOnly.FromDateTime(DateTime.UtcNow));
        var skills = await matcher.SkillsAsync(text, ct);

        // Counted last, so a refused or repeated file takes nothing, and before the model call, so a failed call
        // still counts. No counter, no call: an outage must not open the cap.
        float[] vector;
        try
        {
            if (!await budget.TryTakeAsync(ct))
            {
                response.Headers.RetryAfter =
                    ((int)Math.Ceiling(budget.UntilReset.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return TypedResults.Problem("Today's CV matches are used up. It opens again at 00:00 UTC.", statusCode: 429);
            }
            vector = await embedder.EmbedAsync(CvQuery.For(profile.Title, skills, text), ct);
        }
        catch (AmazonServiceException ex)
        {
            // The message names the AWS error, never the CV.
            logs.CreateLogger("Radar.Cv").LogError("Counting or embedding the CV failed: {Error} {Message}", ex.ErrorCode, ex.Message);
            return TypedResults.Problem("CV matching is not available right now. Try again in a minute.", statusCode: 503);
        }
        var reading = new CvReading(vector, profile, skills);
        var result = await MatchAsync(reading);
        cache.Set(key, reading, TimeSpan.FromMinutes(30));
        return TypedResults.Ok(result);

        async Task<CvMatchResponse> MatchAsync(CvReading cv)
        {
            // What the visitor sets wins over what was read; an empty country means anywhere.
            var prefer = new CvPreferences(level ?? cv.Profile.Level, years,
                country is null ? cv.Profile.Country : country.Length == 0 ? null : country);
            var match = await matcher.MatchAsync(new CvMatchRequest("", cv.Vector, remote, cv.Skills, prefer), ct);
            return match with { Profile = cv.Profile, Applied = prefer, Countries = CvProfileReader.Countries };
        }
    }

    /// <summary>What is kept in memory for 30 minutes per file: no text, no name.</summary>
    private sealed record CvReading(float[] Vector, CvProfile Profile, IReadOnlyList<string> Skills);
}
