using Amazon;
using Amazon.Athena;
using Amazon.Athena.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Microsoft.Extensions.Logging;

namespace Radar.Loader;

public interface IGoldSource
{
    /// <summary>The latest trusted publication: three small S3 reads, no Athena query.</summary>
    Task<GoldPublication> ReadPublicationAsync(CancellationToken ct);

    /// <summary>The publication's tables at their pinned versions.</summary>
    Task<GoldSnapshot> ReadTablesAsync(GoldPublication publication, CancellationToken ct);
}

/// <summary>Reads the published Gold snapshot: marker from S3, tables from Athena at the pinned versions.</summary>
public sealed class AwsGoldSource(GoldOptions options, ILogger<AwsGoldSource> log) : IGoldSource, IDisposable
{
    private AmazonS3Client? _s3;
    private AmazonAthenaClient? _athena;

    public async Task<GoldPublication> ReadPublicationAsync(CancellationToken ct)
    {
        var (s3, _) = await ClientsAsync(ct);
        var marker = await GetTextAsync(s3, "state/pipeline/latest.json", ct);
        var silver = await GetTextAsync(s3, "state/silver/latest.json", ct);
        var runId = System.Text.Json.JsonDocument.Parse(marker).RootElement.GetProperty("run_id").GetString();
        var manifest = await GetTextAsync(s3, $"control/ingestion/run_id={runId}/manifest.json", ct);
        var publication = GoldPublication.Parse(marker, silver, manifest);
        log.LogInformation("Publication {Run} for {Date}, ingested {Age:F1} h ago", publication.RunId,
            publication.SnapshotDate, (DateTimeOffset.UtcNow - publication.IngestedAt).TotalHours);
        return publication;
    }

    public async Task<GoldSnapshot> ReadTablesAsync(GoldPublication publication, CancellationToken ct)
    {
        var (s3, athena) = await ClientsAsync(ct);
        var runner = new AthenaRunner(athena, s3, options, log);
        // The pinned queries run at the same time. Measured locally this gains nothing (the download
        // dominates), but it costs nothing either.
        var jobs = runner.RunAsync(GoldSql.Jobs(publication), ct);
        var skills = runner.RunAsync(GoldSql.SkillDemand(publication), ct);
        var roles = runner.RunAsync(GoldSql.RoleDemand(publication), ct);
        var dictionary = runner.RunAsync(GoldSql.SkillDictionary(publication), ct);
        await Task.WhenAll(jobs, skills, roles, dictionary);
        return new GoldSnapshot(publication,
            (await jobs).Records().Select(GoldJob.From).ToList(),
            (await skills).Records().Select(GoldSkillDemand.From).ToList(),
            (await roles).Records().Select(GoldRoleDemand.From).ToList(),
            (await dictionary).Records().Select(GoldSkill.From).ToList());
    }

    public void Dispose()
    {
        _s3?.Dispose();
        _athena?.Dispose();
    }

    private async Task<(AmazonS3Client S3, AmazonAthenaClient Athena)> ClientsAsync(CancellationToken ct)
    {
        if (_s3 is not null && _athena is not null) return (_s3, _athena);
        options.Validate();
        var region = RegionEndpoint.GetBySystemName(options.Region);
        var credentials = await CredentialsAsync(region, ct);
        _s3 = credentials is null ? new AmazonS3Client(region) : new AmazonS3Client(credentials, region);
        _athena = credentials is null ? new AmazonAthenaClient(region) : new AmazonAthenaClient(credentials, region);
        return (_s3, _athena);
    }

    /// <summary>Assume the pipeline's read-only reader role when configured; otherwise default credentials.</summary>
    private async Task<AWSCredentials?> CredentialsAsync(RegionEndpoint region, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.ReaderRoleArn)) return null;
        using var sts = new AmazonSecurityTokenServiceClient(region);
        var response = await sts.AssumeRoleAsync(new AssumeRoleRequest
        {
            RoleArn = options.ReaderRoleArn, RoleSessionName = "radar-loader", DurationSeconds = 3600,
        }, ct);
        var c = response.Credentials;
        return new SessionAWSCredentials(c.AccessKeyId, c.SecretAccessKey, c.SessionToken);
    }

    private async Task<string> GetTextAsync(IAmazonS3 s3, string key, CancellationToken ct)
    {
        using var response = await s3.GetObjectAsync(options.LakeBucket, key, ct);
        using var reader = new StreamReader(response.ResponseStream);
        return await reader.ReadToEndAsync(ct);
    }
}

internal sealed class AthenaRunner(IAmazonAthena athena, IAmazonS3 s3, GoldOptions options, ILogger log)
{
    public async Task<QueryResult> RunAsync(string sql, CancellationToken ct)
    {
        var id = (await athena.StartQueryExecutionAsync(new StartQueryExecutionRequest
        {
            QueryString = sql,
            QueryExecutionContext = new QueryExecutionContext { Database = options.Database },
            WorkGroup = options.Workgroup,
        }, ct)).QueryExecutionId;

        var deadline = DateTime.UtcNow.AddSeconds(options.QueryTimeoutSeconds);
        while (true)
        {
            var status = (await athena.GetQueryExecutionAsync(new GetQueryExecutionRequest { QueryExecutionId = id }, ct))
                .QueryExecution.Status;
            if (status.State == QueryExecutionState.SUCCEEDED) break;
            if (status.State == QueryExecutionState.FAILED || status.State == QueryExecutionState.CANCELLED)
                throw new GoldUnavailableException($"Athena query {id} {status.State}: {status.StateChangeReason}");
            if (DateTime.UtcNow > deadline)
            {
                await athena.StopQueryExecutionAsync(new StopQueryExecutionRequest { QueryExecutionId = id }, ct);
                throw new TimeoutException($"Athena query {id} exceeded {options.QueryTimeoutSeconds} s");
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        var result = options.ResultsFrom == "api"
            ? await ReadPagesAsync(id, ct)
            : await ReadCsvAsync(id, ct);
        log.LogInformation("Athena {Id}: {Rows} rows ({Reader})", id, result.Rows.Count, options.ResultsFrom);
        return result;
    }

    /// <summary>One download of the result file Athena already wrote instead of ten API pages of 1,000
    /// rows. Measured on 26 Nov 2026: same fingerprint, about 8 s faster per load.</summary>
    private async Task<QueryResult> ReadCsvAsync(string id, CancellationToken ct)
    {
        var location = (await athena.GetQueryExecutionAsync(new GetQueryExecutionRequest { QueryExecutionId = id }, ct))
            .QueryExecution.ResultConfiguration.OutputLocation;
        var uri = new Uri(location);
        using var response = await s3.GetObjectAsync(uri.Host, uri.AbsolutePath.TrimStart('/'), ct);
        using var reader = new StreamReader(response.ResponseStream);
        return AthenaCsv.Parse(await reader.ReadToEndAsync(ct));
    }

    private async Task<QueryResult> ReadPagesAsync(string id, CancellationToken ct)
    {
        // The first row of the first page is the header. Values arrive as text; NULL has no value.
        List<string>? columns = null;
        var rows = new List<string?[]>();
        string? token = null;
        do
        {
            var page = await athena.GetQueryResultsAsync(new GetQueryResultsRequest
            {
                QueryExecutionId = id, NextToken = token, MaxResults = 1000,
            }, ct);
            var data = page.ResultSet?.Rows ?? [];
            var start = 0;
            if (columns is null)
            {
                columns = page.ResultSet?.ResultSetMetadata?.ColumnInfo?.Select(c => c.Name).ToList() ?? [];
                start = 1;
            }
            foreach (var row in data.Skip(start))
                rows.Add((row.Data ?? []).Select(d => d.VarCharValue).ToArray());
            token = page.NextToken;
        } while (!string.IsNullOrEmpty(token));
        return new QueryResult(columns ?? [], rows);
    }
}
