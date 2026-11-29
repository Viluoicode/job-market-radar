using System.Globalization;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Amazon.Runtime;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Radar.Api.Services;

namespace Radar.Api.Endpoints;

public static class CvEndpoints
{
    public const string RateLimit = "cv";
    public const int RequestsPerMinute = 10;

    /// <summary>
    /// Every upload costs a model call, so each instance answers at most <see cref="RequestsPerMinute"/>. This
    /// slows abuse down; it is not a spending cap, because Lambda may run several instances (the shared daily
    /// cap is Sprint 4).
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
        app.MapPost("/api/cv/match", MatchCv)
            .RequireRateLimiting(RateLimit)
            .WithSummary("Match a PDF CV against open postings")
            .WithDescription("Body: the PDF itself (Content-Type: application/pdf, at most 2 MB). The file is read in " +
                             "memory; its text goes to Amazon Bedrock for an embedding. Neither is stored.");
    }

    /// <summary>The database half, called by the CV function through Lambda Invoke. Not routed by CloudFront.</summary>
    public static void MapInternalCv(this IEndpointRouteBuilder app)
    {
        app.MapPost(LambdaCvMatcher.Path, async (CvMatchRequest request, CvMatchService service, CancellationToken ct) =>
                TypedResults.Ok(await service.MatchAsync(request, ct)))
            .ExcludeFromDescription();
    }

    private static async Task<Results<Ok<CvMatchResponse>, ProblemHttpResult>> MatchCv(HttpRequest request,
        HttpResponse response, CvEmbedder embedder, ICvMatcher matcher, IMemoryCache cache, ILoggerFactory logs,
        CancellationToken ct, bool? remote = null)
    {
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

        // The same file again (a refresh, a second click) is answered from memory for a while: no second model
        // call. The key is a hash; the file and its text are not kept, only the result.
        var key = $"cv:{Convert.ToHexString(SHA256.HashData(pdf))}:{remote}";
        if (cache.TryGetValue(key, out CvMatchResponse? cached) && cached is not null)
            return TypedResults.Ok(cached);

        string text;
        try
        {
            text = CvText.Extract(pdf);
        }
        catch (CvRejectedException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: 400);
        }

        float[] vector;
        try
        {
            vector = await embedder.EmbedAsync(text, ct);
        }
        catch (AmazonServiceException ex)
        {
            // The message names the AWS error, never the CV.
            logs.CreateLogger("Radar.Cv").LogError("Embedding the CV failed: {Error} {Message}", ex.ErrorCode, ex.Message);
            return TypedResults.Problem("CV matching is not available right now. Try again in a minute.", statusCode: 503);
        }
        var result = await matcher.MatchAsync(new CvMatchRequest(text, vector, remote), ct);
        cache.Set(key, result, TimeSpan.FromMinutes(30));
        return TypedResults.Ok(result);
    }
}
