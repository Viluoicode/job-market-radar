using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Radar.Infrastructure;

namespace Radar.Loader;

/// <summary>The text a posting is embedded from, and its hash. A changed title, company, skill list or
/// description start changes the hash, and only then is the posting embedded again.</summary>
public static class EmbeddingText
{
    public static string For(GoldJob job)
    {
        var text = $"{job.Title}\n{job.Company}\nSkills: {string.Join(", ", job.Skills)}\n{job.Description}";
        return text.Length > BedrockEmbeddingClient.MaxChars ? text[..BedrockEmbeddingClient.MaxChars] : text;
    }

    /// <summary>128 bits of SHA-256 as 32 hex characters: unique enough for ten thousand postings.</summary>
    public static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
}

/// <summary>
/// Vectors by text hash, for one model. Stored as one gzip binary file (about 4 KB per posting): the export
/// keeps the latest one as a cache and writes one per run for the load step.
/// </summary>
public sealed class EmbeddingSet(string model, Dictionary<string, float[]> vectors)
{
    private const int Format = 1;

    public string Model { get; } = model;
    public IReadOnlyDictionary<string, float[]> Vectors => vectors;

    public async Task WriteAsync(Stream output, CancellationToken ct)
    {
        await using var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        await using var w = new BinaryWriter(gzip, Encoding.UTF8, leaveOpen: true);
        w.Write("RADAR-EMBEDDINGS");
        w.Write(Format);
        w.Write(Model);
        w.Write(RadarDbContext.EmbeddingDimensions);
        w.Write(vectors.Count);
        foreach (var (hash, vector) in vectors)
        {
            ct.ThrowIfCancellationRequested();
            w.Write(hash);
            foreach (var x in vector) w.Write(x);
        }
    }

    public static EmbeddingSet Read(Stream input)
    {
        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var r = new BinaryReader(gzip, Encoding.UTF8, leaveOpen: true);
        if (r.ReadString() != "RADAR-EMBEDDINGS" || r.ReadInt32() != Format)
            throw new InvalidDataException("Not a Radar embeddings file of a known format.");
        var model = r.ReadString();
        var dimensions = r.ReadInt32();
        if (dimensions != RadarDbContext.EmbeddingDimensions)
            throw new InvalidDataException($"Embeddings of {dimensions} dimensions, expected {RadarDbContext.EmbeddingDimensions}.");
        var count = r.ReadInt32();
        var vectors = new Dictionary<string, float[]>(count);
        for (var i = 0; i < count; i++)
        {
            var hash = r.ReadString();
            var vector = new float[dimensions];
            for (var d = 0; d < dimensions; d++) vector[d] = r.ReadSingle();
            vectors[hash] = vector;
        }
        return new EmbeddingSet(model, vectors);
    }
}

/// <param name="Remaining">Texts left without a vector (time budget, throttling or an error); the next export
/// continues with them.</param>
public sealed record EmbeddingStats(int Postings, int Embedded, int Reused, int Remaining);

/// <summary>
/// Embeds the postings whose text is not in the cache yet. The model's quota is 300,000 tokens and 200 requests
/// per minute in this account, and the whole sample is about 4 million tokens, more than one export function may
/// run for. So calls are paced below the quota and stop at a time budget: what is done is kept, the rest waits for
/// the next export. Postings with a role family go first, because CVs are matched against engineering work.
/// <para>A Bedrock failure never fails the export: fresh postings without vectors are better than no postings.</para>
/// </summary>
public sealed class JobEmbedder(IEmbeddingClient client, ILogger<JobEmbedder> log,
    int tokensPerMinute = JobEmbedder.DefaultTokensPerMinute, TimeSpan? budget = null)
{
    public const int DefaultTokensPerMinute = 240_000;   // 80% of the quota: CV uploads share it
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromMinutes(7);
    private const int MaxTokensPerText = 512;            // the model's input limit; longer text is cut

    private readonly TimeSpan _budget = budget ?? DefaultBudget;

    public string Model => client.Model;

    /// <param name="known">Hashes that need no vector (already stored), besides those in the cache.</param>
    public async Task<(EmbeddingSet Set, EmbeddingStats Stats)> EmbedAsync(IReadOnlyList<GoldJob> jobs,
        EmbeddingSet? cache, IReadOnlySet<string>? known, CancellationToken ct)
    {
        var usable = cache is not null && cache.Model == client.Model ? cache.Vectors : null;
        var vectors = new Dictionary<string, float[]>();
        var missing = new List<(string Hash, string Text)>();
        var seen = new HashSet<string>();
        foreach (var job in jobs.OrderBy(j => j.Role is null).ThenBy(j => j.GoldJobId, StringComparer.Ordinal))
        {
            var text = EmbeddingText.For(job);
            var hash = EmbeddingText.Hash(text);
            if (!seen.Add(hash)) continue;
            if (usable is not null && usable.TryGetValue(hash, out var v)) vectors[hash] = v;
            else if (known?.Contains(hash) != true) missing.Add((hash, text));
        }
        var reused = vectors.Count;

        var clock = Stopwatch.StartNew();
        long sent = 0;
        var embedded = 0;
        try
        {
            foreach (var batch in missing.Chunk(BedrockEmbeddingClient.MaxTexts))
            {
                var due = TimeSpan.FromMinutes((double)sent / tokensPerMinute);
                if (due >= _budget || clock.Elapsed >= _budget) break;
                if (due > clock.Elapsed) await Task.Delay(due - clock.Elapsed, ct);
                var result = await client.EmbedAsync(batch.Select(b => b.Text).ToList(), EmbeddingPurpose.Document, ct);
                for (var i = 0; i < batch.Length; i++) vectors[batch[i].Hash] = result[i];
                embedded += batch.Length;
                sent += batch.Sum(b => EstimateTokens(b.Text));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Embedding stopped after {Embedded} of {Missing} texts; the rest waits for the next export",
                embedded, missing.Count);
        }

        var stats = new EmbeddingStats(seen.Count, embedded, reused, missing.Count - embedded);
        log.LogInformation("Embeddings ({Model}): {Postings} texts, {Embedded} embedded now (about {Tokens} tokens in " +
                           "{Seconds:F0} s), {Reused} from the cache, {Remaining} left for the next export",
            client.Model, stats.Postings, stats.Embedded, sent, clock.Elapsed.TotalSeconds, stats.Reused, stats.Remaining);
        return (new EmbeddingSet(client.Model, vectors), stats);
    }

    /// <summary>About four characters per token of English text.</summary>
    private static int EstimateTokens(string text) => Math.Min(MaxTokensPerText, text.Length / 4 + 1);
}
