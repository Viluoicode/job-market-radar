using System.Text.RegularExpressions;

namespace Radar.Loader;

/// <summary>Where the pipeline publishes Gold. Values contain the AWS account ID: set them through
/// environment variables (Gold__LakeBucket, ...) or user secrets, never in a committed file.</summary>
public sealed class GoldOptions
{
    public string Region { get; set; } = "ap-southeast-1";
    public string LakeBucket { get; set; } = "";
    public string Database { get; set; } = "jobmarket_aws_gold_iceberg";
    public string Workgroup { get; set; } = "jobmarket-aws";
    /// <summary>The pipeline's read-only dashboard reader role. Empty = use the caller's own credentials.</summary>
    public string ReaderRoleArn { get; set; } = "";
    public int QueryTimeoutSeconds { get; set; } = 300;
    /// <summary>"csv": download Athena's result file (default). "api": page GetQueryResults (fallback).</summary>
    public string ResultsFrom { get; set; } = "csv";

    public void Validate()
    {
        if (ResultsFrom is not ("csv" or "api"))
            throw new InvalidOperationException("Gold:ResultsFrom must be csv or api.");
        if (string.IsNullOrWhiteSpace(LakeBucket))
            throw new InvalidOperationException("Gold:LakeBucket is not set (env Gold__LakeBucket).");
        if (!Regex.IsMatch(Database, "^[A-Za-z_][A-Za-z0-9_]*$"))
            throw new InvalidOperationException("Gold:Database is not a valid identifier.");
    }
}
