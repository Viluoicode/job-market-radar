using System.Text.Json;
using System.Text.RegularExpressions;

namespace Radar.Loader;

/// <summary>The pipeline's completion marker: one run, one UTC day, the Iceberg snapshot of each Gold table.</summary>
public sealed record GoldPublication(string RunId, DateOnly SnapshotDate, DateTimeOffset IngestedAt,
    IReadOnlyDictionary<string, string> SnapshotIds)
{
    public static readonly string[] RequiredTables =
        ["fact_job_posting", "job_detail", "skill_demand", "demand_by_role", "skill_dictionary"];

    public string Version(string table) => SnapshotIds[table];

    /// <summary>
    /// Trust the marker only when Silver and the ingestion manifest name the same run and day, as the
    /// pipeline's dashboard does. Snapshot ids must be plain digits: they are put into SQL.
    /// </summary>
    public static GoldPublication Parse(string markerJson, string silverStateJson, string manifestJson)
    {
        using var marker = JsonDocument.Parse(markerJson);
        using var silver = JsonDocument.Parse(silverStateJson);
        using var manifest = JsonDocument.Parse(manifestJson);
        var m = marker.RootElement;
        var run = Text(m, "run_id");
        var day = Text(m, "snapshot_date");
        if (run is null || run != Text(silver.RootElement, "run_id") || run != Text(manifest.RootElement, "run_id"))
            throw new GoldUnavailableException("The latest pipeline run is not fully published.");
        if (day != Text(silver.RootElement, "snapshot_date") || day != Text(manifest.RootElement, "snapshot_date"))
            throw new GoldUnavailableException("Publication dates do not match.");
        if (Text(manifest.RootElement, "status") != "SUCCEEDED")
            throw new GoldUnavailableException("Ingestion did not succeed.");
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var snapshotDate))
            throw new GoldUnavailableException("Invalid snapshot date.");
        if (!DateTimeOffset.TryParse(Text(manifest.RootElement, "completed_at"), out var ingestedAt))
            throw new GoldUnavailableException("Invalid ingestion timestamp.");

        var ids = new Dictionary<string, string>();
        if (m.TryGetProperty("iceberg_snapshots", out var snapshots) && snapshots.ValueKind == JsonValueKind.Object)
            foreach (var table in snapshots.EnumerateObject())
                if (table.Value.ValueKind == JsonValueKind.Object && table.Value.TryGetProperty("snapshot_id", out var id))
                    ids[table.Name] = id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText();
        foreach (var table in RequiredTables)
        {
            if (!ids.TryGetValue(table, out var id))
                throw new GoldUnavailableException($"The publication does not name a version of {table} " +
                                                   "(pipeline older than skill_dictionary?).");
            if (!Regex.IsMatch(id, "^[0-9]{1,20}$"))
                throw new GoldUnavailableException($"Invalid snapshot id for {table}.");
        }
        return new GoldPublication(run, snapshotDate, ingestedAt, ids);
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}

public sealed class GoldUnavailableException(string message) : Exception(message);
