using Radar.Api.Services;
using Radar.Domain;
using Radar.Loader;

namespace Radar.Tests;

public class JobLevelTests
{
    [Theory]
    [InlineData("Senior Data Engineer", JobLevel.Senior)]
    [InlineData("Sr. Backend Engineer", JobLevel.Senior)]
    [InlineData("Staff Software Engineer", JobLevel.StaffPlus)]
    [InlineData("Principal Engineer, Infrastructure", JobLevel.StaffPlus)]
    [InlineData("Senior Engineering Manager", JobLevel.Lead)]
    [InlineData("Tech Lead, Payments", JobLevel.Lead)]
    [InlineData("Software Engineer Intern", JobLevel.Intern)]
    [InlineData("Werkstudent Data Analytics", JobLevel.Intern)]
    [InlineData("Junior Frontend Developer", JobLevel.Junior)]
    [InlineData("Software Engineer I", JobLevel.Junior)]
    [InlineData("New Grad Software Engineer", JobLevel.Junior)]
    [InlineData("Software Engineer", JobLevel.NotStated)]
    [InlineData("Software Engineer II", JobLevel.NotStated)]
    [InlineData("AI/ML Engineer", JobLevel.NotStated)]
    [InlineData("", JobLevel.NotStated)]
    [InlineData("Engineering Manager, Payments", JobLevel.Lead)]
    [InlineData("Lead Data Engineer", JobLevel.Lead)]
    [InlineData("Director of Engineering", JobLevel.Lead)]
    [InlineData("Senior Product Manager, Expenses", JobLevel.Senior)]      // senior, but not an engineering lead
    [InlineData("Product Manager, Frontier Risks", JobLevel.NotStated)]
    [InlineData("Services Sales Manager", JobLevel.NotStated)]
    [InlineData("Communications Manager, APAC", JobLevel.NotStated)]
    [InlineData("Staff Accountant", JobLevel.NotStated)]
    [InlineData("Principal Data Scientist", JobLevel.StaffPlus)]
    [InlineData("Product Manager, Developer Ecosystem", JobLevel.NotStated)]
    [InlineData("Senior Manager, Talent Development", JobLevel.Senior)]
    [InlineData("Genie Sales Director (AI/BI)", JobLevel.NotStated)]
    [InlineData("Staff Product Manager, Mobile", JobLevel.NotStated)]
    [InlineData("Network Infrastructure Lead", JobLevel.Lead)]
    [InlineData("Technical Program Manager, Engineering", JobLevel.Lead)]
    public void Level_comes_from_the_title_and_is_never_guessed(string title, JobLevel expected) =>
        Assert.Equal(expected, JobLevels.FromTitle(title));
}

public class DatabaseConnectionTests
{
    [Fact]
    public void Connections_to_rds_skip_the_kerberos_handshake_and_keep_tls()
    {
        const string cs = "Host=db;Database=radar;Username=radar_api;SSL Mode=Require";
        var batch = new Npgsql.NpgsqlConnectionStringBuilder(Radar.Infrastructure.Database.ForBatch(cs));
        using var source = Radar.Infrastructure.Database.IamDataSource(cs, "ap-southeast-1");
        var api = new Npgsql.NpgsqlConnectionStringBuilder(source.ConnectionString);
        foreach (var c in new[] { batch, api })
            Assert.Equal((Npgsql.GssEncryptionMode.Disable, Npgsql.SslMode.Require), (c.GssEncryptionMode, c.SslMode));
    }
}

public class GoldPublicationTests
{
    private const string Run = "d365bd5a-51f8-4e7d-867b-906a919ef6df";

    private static string Marker(string run = Run, string snapshots = """
        {"fact_job_posting":{"snapshot_id":"5091172160944352352","rows":9150},
         "job_detail":{"snapshot_id":"111","rows":9150},"skill_demand":{"snapshot_id":"222","rows":849},
         "demand_by_role":{"snapshot_id":"333","rows":15},"role_opportunity":{"snapshot_id":"444","rows":15},
         "skill_dictionary":{"snapshot_id":"555","rows":83}}
        """) =>
        $$"""{"run_id":"{{run}}","snapshot_date":"2026-11-26","iceberg_snapshots":{{snapshots}}}""";

    private const string Silver = $$"""{"run_id":"{{Run}}","snapshot_date":"2026-11-26"}""";
    private const string Manifest = $$"""
        {"run_id":"{{Run}}","snapshot_date":"2026-11-26","status":"SUCCEEDED","completed_at":"2026-11-26T06:58:00+00:00"}
        """;

    [Fact]
    public void A_consistent_publication_names_every_pinned_version()
    {
        var p = GoldPublication.Parse(Marker(), Silver, Manifest);
        Assert.Equal(new DateOnly(2026, 11, 26), p.SnapshotDate);
        Assert.Equal("5091172160944352352", p.Version("fact_job_posting"));   // kept as text: exceeds 2^53
        Assert.Equal("222", p.Version("skill_demand"));
    }

    [Fact]
    public void A_marker_ahead_of_silver_is_not_trusted() =>
        Assert.Throws<GoldUnavailableException>(() => GoldPublication.Parse(Marker(run: "other"), Silver, Manifest));

    [Fact]
    public void A_failed_ingestion_is_not_trusted() =>
        Assert.Throws<GoldUnavailableException>(() =>
            GoldPublication.Parse(Marker(), Silver, Manifest.Replace("SUCCEEDED", "FAILED")));

    [Fact]
    public void A_marker_from_before_job_detail_is_rejected_with_a_reason()
    {
        var old = Marker(snapshots: """{"fact_job_posting":{"snapshot_id":"1"},"demand_by_role":{"snapshot_id":"2"}}""");
        var error = Assert.Throws<GoldUnavailableException>(() => GoldPublication.Parse(old, Silver, Manifest));
        Assert.Contains("job_detail", error.Message);
    }

    [Fact]
    public void A_marker_from_before_the_skill_dictionary_is_rejected_with_a_reason()
    {
        var old = Marker(snapshots: """
            {"fact_job_posting":{"snapshot_id":"1"},"job_detail":{"snapshot_id":"2"},
             "skill_demand":{"snapshot_id":"3"},"demand_by_role":{"snapshot_id":"4"}}
            """);
        var error = Assert.Throws<GoldUnavailableException>(() => GoldPublication.Parse(old, Silver, Manifest));
        Assert.Contains("skill_dictionary", error.Message);
    }

    [Theory]
    [InlineData("1 OR 1=1")]
    [InlineData("12; DROP TABLE x")]
    [InlineData("")]
    public void Snapshot_ids_must_be_digits_because_they_go_into_sql(string id)
    {
        var bad = Marker(snapshots: $$$"""
            {"fact_job_posting":{"snapshot_id":"{{{id}}}"},"job_detail":{"snapshot_id":"1"},
             "skill_demand":{"snapshot_id":"2"},"demand_by_role":{"snapshot_id":"3"},"skill_dictionary":{"snapshot_id":"4"}}
            """);
        Assert.Throws<GoldUnavailableException>(() => GoldPublication.Parse(bad, Silver, Manifest));
    }

    [Fact]
    public void Every_query_reads_the_pinned_version_of_its_table()
    {
        var p = GoldPublication.Parse(Marker(), Silver, Manifest);
        Assert.Contains("fact_job_posting FOR VERSION AS OF 5091172160944352352", GoldSql.Jobs(p));
        Assert.Contains("job_detail FOR VERSION AS OF 111", GoldSql.Jobs(p));
        Assert.Contains("DATE '2026-11-26'", GoldSql.Jobs(p));
        Assert.Contains("skill_demand FOR VERSION AS OF 222", GoldSql.SkillDemand(p));
        Assert.Contains("demand_by_role FOR VERSION AS OF 333", GoldSql.RoleDemand(p));
        Assert.Contains("skill_dictionary FOR VERSION AS OF 555", GoldSql.SkillDictionary(p));
    }
}

public class GoldRowTests
{
    private static readonly string[] Columns =
    [
        "job_id", "source", "board_token", "company", "title", "location", "is_remote", "apply_url", "posted_at",
        "first_seen_at", "last_seen_at", "role", "description", "skills", "salary_min", "salary_max",
        "salary_currency", "salary_interval", "salary_range_plausible",
    ];

    [Fact]
    public void An_athena_row_maps_to_a_job_with_nulls_kept_as_nulls()
    {
        string?[] values =
        [
            "abc", "ashby", "openai", "OpenAI", "Senior Data Engineer", "SF", null, "https://x", null,
            "2026-11-20T01:02:03.000Z", "2026-11-26T06:55:05.123456Z", "Data Engineer", "Spark and SQL",
            "Python|SQL|Spark", "1.65E5", "330000.0", "USD", "year", "true",
        ];
        var job = new QueryResult(Columns, [values]).Records().Select(GoldJob.From).Single();
        Assert.Null(job.IsRemote);                         // not stated stays unknown
        Assert.Null(job.PostedAt);
        Assert.Equal(JobLevel.Senior, job.Level);
        Assert.Equal(["Python", "SQL", "Spark"], job.Skills);
        Assert.Equal(165000m, job.SalaryMin);              // Athena may print doubles in E notation
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 6, 55, 5, 123, TimeSpan.Zero).AddTicks(4560), job.LastSeenAt);
        Assert.True(job.SalaryRangePlausible);
    }

    [Fact]
    public void A_job_without_skills_or_salary_is_valid()
    {
        string?[] values =
        [
            "abc", "greenhouse", "b", null, "Office Manager", null, "false", null, null,
            "2026-11-20T01:02:03Z", "2026-11-26T06:55:05Z", null, null, "", null, null, null, null, null,
        ];
        var job = new QueryResult(Columns, [values]).Records().Select(GoldJob.From).Single();
        Assert.Empty(job.Skills);
        Assert.False(job.IsRemote);
        Assert.Null(job.SalaryMin);
        Assert.Equal(JobLevel.NotStated, job.Level);       // "Manager" outside engineering is not a level
    }

    [Fact]
    public void A_skill_demand_row_with_null_role_is_the_all_postings_scope()
    {
        string[] columns = ["snapshot_date", "role", "skill", "category", "skill_rank", "job_count", "company_count",
                            "posting_total", "share_pct"];
        string?[] values = ["2026-11-26", null, "Python", "language", "1", "1899", "202", "9150", "20.8"];
        var row = new QueryResult(columns, [values]).Records().Select(GoldSkillDemand.From).Single();
        Assert.Null(row.Role);
        Assert.Equal(20.8m, row.SharePct);
    }
}

public class ApiHelperTests
{
    [Theory]
    [InlineData("Data Engineer", "data-engineer")]
    [InlineData("DevOps / SRE / Platform", "devops-sre-platform")]
    [InlineData("Software Engineer (General)", "software-engineer-general")]
    public void Role_slugs_are_url_friendly(string role, string slug) => Assert.Equal(slug, Roles.Slug(role));

    [Fact]
    public void Weekly_points_average_days_from_monday()
    {
        var weekly = TrendService.Weekly([
            (new DateOnly(2026, 11, 23), 10m),   // Monday
            (new DateOnly(2026, 11, 26), 20m),   // Thursday, same week
            (new DateOnly(2026, 11, 30), 30m),   // next Monday
        ]);
        Assert.Equal([new WeeklyPoint(new DateOnly(2026, 11, 23), 15m), new WeeklyPoint(new DateOnly(2026, 11, 30), 30m)],
            weekly);
        Assert.Equal(new DateOnly(2026, 11, 23), TrendService.WeekStart(new DateOnly(2026, 11, 29)));   // Sunday
    }
}

public class GoldSnapshotFileTests
{
    private static GoldSnapshot Sample() => Gold.Snapshot("run-1", new DateOnly(2026, 11, 26),
        Gold.Job("a", "Senior Data Engineer", "Data Engineer", ["Python", "SQL"], "Spark, \"quoted\"\nand ünïcode",
                 salaryMin: 150000.5m, salaryMax: 190000, remote: true),
        Gold.Job("b", "Office Manager", "Data Engineer", []));

    [Fact]
    public async Task A_snapshot_survives_the_file_with_the_same_fingerprint()
    {
        var snapshot = Sample();
        using var file = new MemoryStream();
        await GoldSnapshotFile.WriteAsync(snapshot, file, default);
        file.Position = 0;
        var read = await GoldSnapshotFile.ReadAsync(file, default);
        Assert.Equal(snapshot.Fingerprint(), read.Fingerprint());
        Assert.Equal("1", read.Publication.Version("fact_job_posting"));
        Assert.Equal(JobLevel.Senior, read.Jobs[0].Level);
        Assert.Equal(150000.5m, read.Jobs[0].SalaryMin);
    }

    [Fact]
    public async Task An_edited_file_is_refused()
    {
        using var file = new MemoryStream();
        await GoldSnapshotFile.WriteAsync(Sample(), file, default);
        file.Position = 0;
        string json;
        using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip))
            json = await reader.ReadToEndAsync();

        using var edited = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(edited, System.IO.Compression.CompressionLevel.Fastest, true))
        using (var writer = new StreamWriter(gzip))
            await writer.WriteAsync(json.Replace("Senior Data Engineer", "Staff Data Engineer"));
        edited.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => GoldSnapshotFile.ReadAsync(edited, default));
    }
}

public class AthenaCsvTests
{
    [Fact]
    public void Quoted_values_keep_commas_quotes_and_newlines_and_unquoted_empty_is_null()
    {
        const string csv = "\"job_id\",\"role\",\"description\",\"salary_min\"\n" +
                           "\"a\",,\"Build \"\"fast\"\" pipelines,\nthen ship\",\"150000.0\"\n" +
                           "\"b\",\"Data Engineer\",\"\",\n";
        var result = AthenaCsv.Parse(csv);
        Assert.Equal(["job_id", "role", "description", "salary_min"], result.Columns);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal<string?[]>(["a", null, "Build \"fast\" pipelines,\nthen ship", "150000.0"], result.Rows[0]);
        Assert.Equal<string?[]>(["b", "Data Engineer", "", null], result.Rows[1]);
    }

    [Fact]
    public void Windows_line_endings_and_a_missing_final_newline_are_accepted()
    {
        var result = AthenaCsv.Parse("\"x\",\"y\"\r\n\"1\",\"2\"");
        Assert.Equal<string?[]>(["1", "2"], result.Rows.Single());
    }

    [Fact]
    public void A_header_only_file_has_no_rows() => Assert.Empty(AthenaCsv.Parse("\"x\"\n").Rows);

    [Fact]
    public void A_truncated_file_fails_instead_of_loading_half_a_value() =>
        Assert.Throws<FormatException>(() => AthenaCsv.Parse("\"x\"\n\"unterminated"));
}
