using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Radar.Domain;
using Radar.Infrastructure;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Radar.Api.Services;

/// <summary>A CV the service will not read, with a message the user can act on.</summary>
public sealed class CvRejectedException(string message) : Exception(message);

/// <summary>Plain text of a PDF CV. The file is read in memory and never stored.</summary>
public static partial class CvText
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxPages = 10;
    public const int MinChars = 200;

    public static string Extract(byte[] pdf)
    {
        if (pdf.Length < 5 || !pdf.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
            throw new CvRejectedException("The file is not a PDF.");
        try
        {
            using var document = PdfDocument.Open(pdf);
            if (document.NumberOfPages > MaxPages)
                throw new CvRejectedException($"The CV has {document.NumberOfPages} pages; at most {MaxPages} are read.");
            var text = new StringBuilder();
            foreach (var page in document.GetPages())
                text.AppendLine(ContentOrderTextExtractor.GetText(page));
            var clean = Spaces().Replace(text.ToString(), " ").Trim();
            if (clean.Length > SkillMatcher.TextLimit) clean = clean[..SkillMatcher.TextLimit];
            if (clean.Length < MinChars)
                throw new CvRejectedException("No text found in the PDF. A scanned CV (an image) cannot be read; " +
                                              "export it from a text editor instead.");
            return clean;
        }
        catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException)
        {
            throw new CvRejectedException("The PDF is password-protected.");
        }
        catch (Exception ex) when (ex is not CvRejectedException)
        {
            throw new CvRejectedException("The PDF could not be read.");
        }
    }

    [GeneratedRegex(@"[ \t\r\f\v]+")]
    private static partial Regex Spaces();
}

/// <summary>The CV as one query vector: up to five chunks of the model's input size, averaged.</summary>
public sealed class CvEmbedder(IEmbeddingClient client)
{
    public const int MaxChunks = 5;

    public async Task<float[]> EmbedAsync(string text, CancellationToken ct)
    {
        var chunks = Chunks(text, BedrockEmbeddingClient.MaxChars).Take(MaxChunks).ToList();
        var vectors = await client.EmbedAsync(chunks, EmbeddingPurpose.Query, ct);
        return Vectors.MeanNormalized(vectors);
    }

    /// <summary>Pieces of at most <paramref name="size"/> characters, cut at a space when there is one.</summary>
    public static IEnumerable<string> Chunks(string text, int size)
    {
        var start = 0;
        while (start < text.Length)
        {
            var length = Math.Min(size, text.Length - start);
            if (start + length < text.Length && text.LastIndexOf(' ', start + length - 1, length) is var space and > 0
                && space > start)
                length = space - start;
            var chunk = text.Substring(start, length).Trim();
            if (chunk.Length > 0) yield return chunk;
            start += length;
        }
    }
}

/// <summary>Runs the database half of a CV match.</summary>
public interface ICvMatcher
{
    Task<CvMatchResponse> MatchAsync(CvMatchRequest request, CancellationToken ct);
}

/// <summary>Local and tests: one process holds both halves.</summary>
public sealed class InProcessCvMatcher(CvMatchService service) : ICvMatcher
{
    public Task<CvMatchResponse> MatchAsync(CvMatchRequest request, CancellationToken ct) => service.MatchAsync(request, ct);
}

/// <summary>
/// On AWS the CV function runs outside the VPC (it calls Bedrock) and the database is private, so it invokes
/// the API function directly with an HTTP API event for <c>/internal/cv/match</c>. CloudFront routes nothing to
/// <c>/internal</c>, so only a caller allowed to invoke the function can reach it (ADR 004).
/// </summary>
public sealed class LambdaCvMatcher(IAmazonLambda lambda, string functionName) : ICvMatcher
{
    public const string Path = "/internal/cv/match";
    // Same shape as the API writes: camelCase, enums as text.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<CvMatchResponse> MatchAsync(CvMatchRequest request, CancellationToken ct)
    {
        var response = await lambda.InvokeAsync(new InvokeRequest
        {
            FunctionName = functionName,
            Payload = JsonSerializer.Serialize(Event(JsonSerializer.Serialize(request, Json))),
        }, ct);
        if (response.FunctionError is { } error)
            throw new InvalidOperationException($"The API function failed: {error}");
        return Read(response.Payload);
    }

    /// <summary>The match inside the function's HTTP API reply.</summary>
    public static CvMatchResponse Read(Stream payload)
    {
        using var reply = JsonDocument.Parse(payload);
        var status = reply.RootElement.GetProperty("statusCode").GetInt32();
        var body = reply.RootElement.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        if (reply.RootElement.TryGetProperty("isBase64Encoded", out var encoded) && encoded.GetBoolean())
            body = Encoding.UTF8.GetString(Convert.FromBase64String(body));
        if (status != 200)
            throw new InvalidOperationException($"The API function answered {status}: {body[..Math.Min(body.Length, 300)]}");
        return JsonSerializer.Deserialize<CvMatchResponse>(body, Json)
               ?? throw new InvalidDataException("Empty match response.");
    }

    /// <summary>An API Gateway HTTP API (payload 2.0) event, the format the API function's host reads.</summary>
    public static object Event(string body) => new Dictionary<string, object>
    {
        ["version"] = "2.0",
        ["routeKey"] = "$default",
        ["rawPath"] = Path,
        ["rawQueryString"] = "",
        ["headers"] = new Dictionary<string, string> { ["content-type"] = "application/json" },
        ["requestContext"] = new Dictionary<string, object>
        {
            ["routeKey"] = "$default",
            ["stage"] = "$default",
            ["requestId"] = Guid.NewGuid().ToString(),
            ["timeEpoch"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["domainName"] = "internal",
            ["http"] = new Dictionary<string, string>
            {
                ["method"] = "POST", ["path"] = Path, ["protocol"] = "HTTP/1.1", ["sourceIp"] = "127.0.0.1",
                ["userAgent"] = "radar-cv",
            },
        },
        ["body"] = body,
        ["isBase64Encoded"] = false,
    };
}
