using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Radar.Api.Services;

/// <summary>The daily allowance of paid model calls for CV uploads, shared by every instance.</summary>
public interface ICvBudget
{
    /// <summary>Takes one upload from today's allowance; false when it is used up. Throws when the counter cannot
    /// be read: the caller must then refuse, because an uncounted call is an uncapped one.</summary>
    Task<bool> TryTakeAsync(CancellationToken ct);

    /// <summary>How long until the allowance starts again.</summary>
    TimeSpan UntilReset { get; }
}

/// <summary>Local development: no counter.</summary>
public sealed class UnlimitedCvBudget : ICvBudget
{
    public Task<bool> TryTakeAsync(CancellationToken ct) => Task.FromResult(true);
    public TimeSpan UntilReset => TimeSpan.Zero;
}

/// <summary>
/// One DynamoDB item per UTC day. A single conditional update both checks and counts, so ten instances at once
/// cannot pass the limit together. Items expire by TTL; they hold a number, nothing about the CVs.
/// </summary>
public sealed class DynamoCvBudget(IAmazonDynamoDB dynamo, string table, int dailyLimit, TimeProvider clock) : ICvBudget
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(40);

    public TimeSpan UntilReset
    {
        get
        {
            var now = clock.GetUtcNow();
            return new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero) - now;
        }
    }

    public async Task<bool> TryTakeAsync(CancellationToken ct)
    {
        if (dailyLimit <= 0) return false;   // 0 switches CV matching off without a deployment
        var now = clock.GetUtcNow();
        try
        {
            await dynamo.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = table,
                Key = new() { ["day"] = new AttributeValue { S = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) } },
                UpdateExpression = "SET expires_at = :expires ADD uploads :one",
                ConditionExpression = "attribute_not_exists(uploads) OR uploads < :limit",
                ExpressionAttributeValues = new()
                {
                    [":one"] = Number(1),
                    [":limit"] = Number(dailyLimit),
                    [":expires"] = Number(now.Add(Keep).ToUnixTimeSeconds()),
                },
            }, ct);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    private static AttributeValue Number(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };
}
