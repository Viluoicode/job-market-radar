using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Radar.Infrastructure;

namespace Radar.Api.Services;

/// <summary>
/// Caches read responses (Redis, or memory when Redis is not configured). Every key starts with the
/// latest loaded pipeline run, so a new load makes old entries unreachable without explicit eviction.
/// A cache failure never fails the request: it falls through to the database.
/// </summary>
public sealed class ResponseCache(IDistributedCache cache, RadarDbContext db, ILogger<ResponseCache> log)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<(T Value, bool Hit)> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> create,
        CancellationToken ct)
    {
        var version = await db.LoadRuns.OrderByDescending(r => r.LoadedAt).Select(r => r.PipelineRunId)
            .FirstOrDefaultAsync(ct) ?? "empty";
        var fullKey = $"radar:{version}:{key}";
        try
        {
            if (await cache.GetStringAsync(fullKey, ct) is { } cached)
                return (JsonSerializer.Deserialize<T>(cached, Json)!, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Cache read failed for {Key}; serving from the database", fullKey);
        }

        var value = await create(ct);
        try
        {
            await cache.SetStringAsync(fullKey, JsonSerializer.Serialize(value, Json),
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Cache write failed for {Key}", fullKey);
        }
        return (value, false);
    }
}
