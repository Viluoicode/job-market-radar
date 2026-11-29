using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.S3;
using Amazon.S3.Model;

namespace Radar.Loader;

/// <summary>
/// A Gold snapshot as one gzip JSON file: what the export step (outside the VPC, next to Athena) hands to the
/// load step (inside the VPC, next to Postgres). The file carries the snapshot's fingerprint; reading checks
/// it again, so a truncated or edited file is refused instead of loaded.
/// </summary>
public static class GoldSnapshotFile
{
    public const int Format = 2;   // 2: carries the skill dictionary

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record Envelope(int Format, string Fingerprint, GoldSnapshot Snapshot);

    public static async Task WriteAsync(GoldSnapshot snapshot, Stream output, CancellationToken ct)
    {
        await using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
        await JsonSerializer.SerializeAsync(gzip, new Envelope(Format, snapshot.Fingerprint(), snapshot), Json, ct);
    }

    public static async Task<GoldSnapshot> ReadAsync(Stream input, CancellationToken ct)
    {
        await using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        var envelope = await JsonSerializer.DeserializeAsync<Envelope>(gzip, Json, ct)
                       ?? throw new InvalidDataException("The snapshot file is empty.");
        if (envelope.Format != Format)
            throw new InvalidDataException($"Snapshot format {envelope.Format}, expected {Format}.");
        var actual = envelope.Snapshot.Fingerprint();
        if (actual != envelope.Fingerprint)
            throw new InvalidDataException($"Snapshot fingerprint {actual} does not match the file's {envelope.Fingerprint}.");
        return envelope.Snapshot;
    }
}

/// <summary>
/// Radar's own bucket of exported snapshots, per pipeline run: <c>snapshot.json.gz</c> (whose creation starts the
/// load function) and <c>embeddings.bin.gz</c> (written first). The newest embeddings file is also kept under
/// <c>gold/embeddings/</c> as the cache the next export starts from.
/// </summary>
public sealed class SnapshotStore(IAmazonS3 s3, string bucket)
{
    public static string Key(string runId) => $"gold/run_id={runId}/snapshot.json.gz";
    public static string EmbeddingsKey(string runId) => $"gold/run_id={runId}/embeddings.bin.gz";
    public static string CacheKey(string model) => $"gold/embeddings/{model}.bin.gz";

    /// <summary>The run id in a snapshot key, e.g. from the S3 event that starts the load.</summary>
    public static string RunIdOf(string snapshotKey) =>
        snapshotKey.Split('/').FirstOrDefault(p => p.StartsWith("run_id=", StringComparison.Ordinal))?["run_id=".Length..]
        ?? throw new ArgumentException($"No run id in {snapshotKey}");

    public async Task<bool> ExistsAsync(string runId, CancellationToken ct) => await ExistsKeyAsync(Key(runId), ct);

    private async Task<bool> ExistsKeyAsync(string key, CancellationToken ct)
    {
        try
        {
            await s3.GetObjectMetadataAsync(bucket, key, ct);
            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task PutEmbeddingsAsync(string runId, EmbeddingSet set, CancellationToken ct)
    {
        using var body = new MemoryStream();
        await set.WriteAsync(body, ct);
        foreach (var key in new[] { EmbeddingsKey(runId), CacheKey(set.Model) })
        {
            body.Position = 0;
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket, Key = key, InputStream = body, AutoCloseStream = false,
                ContentType = "application/octet-stream",
            }, ct);
        }
    }

    public Task<EmbeddingSet?> GetEmbeddingsAsync(string runId, CancellationToken ct) => GetSetAsync(EmbeddingsKey(runId), ct);

    public Task<EmbeddingSet?> GetCacheAsync(string model, CancellationToken ct) => GetSetAsync(CacheKey(model), ct);

    private async Task<EmbeddingSet?> GetSetAsync(string key, CancellationToken ct)
    {
        if (!await ExistsKeyAsync(key, ct)) return null;
        using var response = await s3.GetObjectAsync(bucket, key, ct);
        using var body = new MemoryStream();
        await response.ResponseStream.CopyToAsync(body, ct);
        body.Position = 0;
        return EmbeddingSet.Read(body);
    }

    public async Task<string> PutAsync(GoldSnapshot snapshot, CancellationToken ct)
    {
        using var body = new MemoryStream();
        await GoldSnapshotFile.WriteAsync(snapshot, body, ct);
        body.Position = 0;
        var key = Key(snapshot.Publication.RunId);
        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket, Key = key, InputStream = body, ContentType = "application/gzip",
        }, ct);
        return key;
    }

    public async Task<GoldSnapshot> GetAsync(string key, CancellationToken ct)
    {
        using var response = await s3.GetObjectAsync(bucket, key, ct);
        using var body = new MemoryStream();
        await response.ResponseStream.CopyToAsync(body, ct);
        body.Position = 0;
        return await GoldSnapshotFile.ReadAsync(body, ct);
    }
}
