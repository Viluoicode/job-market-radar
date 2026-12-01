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

/// <summary>The text a CV is embedded from.</summary>
public static class CvQuery
{
    /// <summary>
    /// The latest job title and the skills, the shape a posting's text starts with. A whole CV is mostly employers,
    /// schools and contact lines, and its nearest postings were those with a long company introduction: a recruiter
    /// and a vice president among the 25 nearest to a data engineer (ADR 003). Only a CV without a recognised title
    /// is embedded whole.
    /// </summary>
    public static string For(string? title, IReadOnlyList<string> skills, string text) =>
        title is null ? text : skills.Count == 0 ? title : $"{title}\nSkills: {string.Join(", ", skills)}";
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

public sealed record CvSkillsRequest(string Text);

/// <summary>Runs the database half of a CV match.</summary>
public interface ICvMatcher
{
    /// <summary>The dictionary skills a CV names (the dictionary is in the database).</summary>
    Task<IReadOnlyList<string>> SkillsAsync(string text, CancellationToken ct);

    Task<CvMatchResponse> MatchAsync(CvMatchRequest request, CancellationToken ct);
}

/// <summary>Local and tests: one process holds both halves.</summary>
public sealed class InProcessCvMatcher(CvMatchService service) : ICvMatcher
{
    public Task<IReadOnlyList<string>> SkillsAsync(string text, CancellationToken ct) => service.SkillsAsync(text, ct);

    public Task<CvMatchResponse> MatchAsync(CvMatchRequest request, CancellationToken ct) => service.MatchAsync(request, ct);
}

/// <summary>
/// On AWS the CV function runs outside the VPC (it calls Bedrock) and the database is private, so it invokes
/// the API function directly with an HTTP API event for a path under <c>/internal/cv</c>. CloudFront routes nothing to
/// <c>/internal</c>, so only a caller allowed to invoke the function can reach it (ADR 004).
/// </summary>
public sealed class LambdaCvMatcher(IAmazonLambda lambda, string functionName) : ICvMatcher
{
    public const string Path = "/internal/cv/match";
    public const string SkillsPath = "/internal/cv/skills";
    // Same shape as the API writes: camelCase, enums as text.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<IReadOnlyList<string>> SkillsAsync(string text, CancellationToken ct) =>
        Read<List<string>>(await InvokeAsync(SkillsPath, new CvSkillsRequest(text), ct));

    public async Task<CvMatchResponse> MatchAsync(CvMatchRequest request, CancellationToken ct) =>
        Read<CvMatchResponse>(await InvokeAsync(Path, request, ct));

    private async Task<Stream> InvokeAsync(string path, object request, CancellationToken ct)
    {
        var response = await lambda.InvokeAsync(new InvokeRequest
        {
            FunctionName = functionName,
            Payload = JsonSerializer.Serialize(Event(path, JsonSerializer.Serialize(request, Json))),
        }, ct);
        if (response.FunctionError is { } error)
            throw new InvalidOperationException($"The API function failed: {error}");
        return response.Payload;
    }

    /// <summary>The body inside the function's HTTP API reply.</summary>
    public static T Read<T>(Stream payload)
    {
        using var reply = JsonDocument.Parse(payload);
        var status = reply.RootElement.GetProperty("statusCode").GetInt32();
        var body = reply.RootElement.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        if (reply.RootElement.TryGetProperty("isBase64Encoded", out var encoded) && encoded.GetBoolean())
            body = Encoding.UTF8.GetString(Convert.FromBase64String(body));
        if (status != 200)
            throw new InvalidOperationException($"The API function answered {status}: {body[..Math.Min(body.Length, 300)]}");
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("Empty reply.");
    }

    /// <summary>An API Gateway HTTP API (payload 2.0) event, the format the API function's host reads.</summary>
    public static object Event(string path, string body) => new Dictionary<string, object>
    {
        ["version"] = "2.0",
        ["routeKey"] = "$default",
        ["rawPath"] = path,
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
                ["method"] = "POST", ["path"] = path, ["protocol"] = "HTTP/1.1", ["sourceIp"] = "127.0.0.1",
                ["userAgent"] = "radar-cv",
            },
        },
        ["body"] = body,
        ["isBase64Encoded"] = false,
    };
}
