using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;

namespace Radar.Infrastructure;

/// <summary>What a text is embedded for: Cohere embeds stored documents and search queries differently.</summary>
public enum EmbeddingPurpose { Document, Query }

public interface IEmbeddingClient
{
    /// <summary>Model id, part of every cache key: vectors of two models are not comparable.</summary>
    string Model { get; }

    /// <summary>One vector of <see cref="RadarDbContext.EmbeddingDimensions"/> floats per text, in order.</summary>
    Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct);
}

/// <summary>
/// Cohere Embed Multilingual v3 on Amazon Bedrock (on-demand in ap-southeast-1; Titan v2 is not offered there).
/// 1,024 dimensions, up to 96 texts of 2,048 characters per call, longer input cut at the end. Multilingual,
/// so a Vietnamese CV and an English posting land in one space.
/// </summary>
public sealed class BedrockEmbeddingClient(IAmazonBedrockRuntime bedrock) : IEmbeddingClient, IDisposable
{
    public const string ModelId = "cohere.embed-multilingual-v3";
    public const int MaxTexts = 96;
    public const int MaxChars = 2048;

    public BedrockEmbeddingClient(string region) : this(new AmazonBedrockRuntimeClient(new AmazonBedrockRuntimeConfig
    {
        RegionEndpoint = RegionEndpoint.GetBySystemName(region),
        RetryMode = RequestRetryMode.Standard, MaxErrorRetry = 4,   // throttling is retried with backoff
        Timeout = TimeSpan.FromSeconds(20),
    }))
    {
    }

    public string Model => ModelId;

    private sealed record Request(
        [property: JsonPropertyName("texts")] IReadOnlyList<string> Texts,
        [property: JsonPropertyName("input_type")] string InputType,
        [property: JsonPropertyName("truncate")] string Truncate);

    private sealed record Response([property: JsonPropertyName("embeddings")] float[][] Embeddings);

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct)
    {
        if (texts.Count is 0 or > MaxTexts)
            throw new ArgumentOutOfRangeException(nameof(texts), $"1-{MaxTexts} texts per call");
        var body = JsonSerializer.SerializeToUtf8Bytes(new Request(
            texts.Select(t => t.Length > MaxChars ? t[..MaxChars] : t).ToList(),
            purpose == EmbeddingPurpose.Query ? "search_query" : "search_document", "END"));
        var response = await bedrock.InvokeModelAsync(new InvokeModelRequest
        {
            ModelId = ModelId, ContentType = "application/json", Accept = "application/json",
            Body = new MemoryStream(body),
        }, ct);
        await using var stream = response.Body;
        var result = await JsonSerializer.DeserializeAsync<Response>(stream, cancellationToken: ct)
                     ?? throw new InvalidDataException("Empty Bedrock response.");
        if (result.Embeddings.Length != texts.Count ||
            result.Embeddings.Any(e => e.Length != RadarDbContext.EmbeddingDimensions))
            throw new InvalidDataException(
                $"Bedrock returned {result.Embeddings.Length} vectors for {texts.Count} texts, or a wrong dimension.");
        return result.Embeddings;
    }

    public void Dispose() => bedrock.Dispose();
}

public static class Vectors
{
    /// <summary>Mean of several unit vectors, scaled back to unit length (cosine distance only needs the
    /// direction). Used to combine the chunks of a long CV into one query.</summary>
    public static float[] MeanNormalized(IReadOnlyList<float[]> vectors)
    {
        var mean = new float[vectors[0].Length];
        foreach (var v in vectors)
            for (var i = 0; i < mean.Length; i++)
                mean[i] += v[i];
        var norm = MathF.Sqrt(mean.Sum(x => x * x));
        if (norm > 0)
            for (var i = 0; i < mean.Length; i++)
                mean[i] /= norm;
        return mean;
    }
}
