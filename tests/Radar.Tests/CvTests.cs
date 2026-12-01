using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radar.Api.Endpoints;
using Radar.Api.Services;
using Radar.Domain;
using Radar.Infrastructure;
using Radar.Loader;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Radar.Tests;

public class SkillMatcherTests
{
    private static readonly SkillMatcher Matcher = new(Gold.Dictionary.Select(d => d.ToDefinition()));

    // The pipeline's own cases (tests/test_silver_to_gold.py): the published regexes must read the same in .NET.
    [Theory]
    [InlineData("Java and JavaScript", "Java,JavaScript")]
    [InlineData("NoSQL, MySQL and SQL", "MySQL,NoSQL,SQL")]
    [InlineData("Python, Go, or Rust", "Go,Python,Rust")]
    [InlineData("Backend Engineer (Go)", "Go")]
    [InlineData("you will go to market and make good calls", "")]
    [InlineData("C# and .NET Core, ASP.NET", ".NET,C#")]
    [InlineData("C++ and CPP", "C++")]
    [InlineData("react quickly to incidents", "")]
    [InlineData("Spring Boot", "Spring")]
    [InlineData("spring 2027 internship", "")]
    [InlineData("Apache Spark and Kafka", "Kafka,Spark")]
    [InlineData("helm charts on k8s", "Helm,Kubernetes")]
    [InlineData("git and GitHub Actions", "Git,GitHub Actions")]
    [InlineData("SwiftUI", "Swift")]
    [InlineData("Node.js", "Node.js")]
    public void The_pipeline_regexes_find_the_same_skills_in_dotnet(string text, string expected) =>
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), Matcher.Find("", text));

    [Fact]
    public void Every_published_pattern_compiles_and_only_the_first_20000_characters_count()
    {
        Assert.Equal(83, Matcher.Count);
        Assert.Equal(["Rust"], Matcher.Find("Rust Engineer", null));
        Assert.Empty(Matcher.Find("", new string('x', SkillMatcher.TextLimit) + " Kafka"));
    }

    [Theory]
    [InlineData("Databricks", "Databricks", true)]
    [InlineData("Elasticsearch", "Elastic", true)]
    [InlineData("Go", "Gong", false)]
    [InlineData("Git", "GitLab", false)]
    public void The_employer_rule_matches_the_pipeline(string skill, string company, bool expected) =>
        Assert.Equal(expected, SkillMatcher.IsEmployerName(skill, company));

    [Fact]
    public void Parity_with_gold_counts_only_real_disagreements()
    {
        var snapshot = Gold.Snapshot("run-1", new DateOnly(2026, 11, 26),
            Gold.Job("a", "Data Engineer", "Data Engineer", ["Python", "SQL"], "Python and SQL"),
            Gold.Job("b", "Backend Engineer", "Backend Engineer", ["Go"], "Go and Kafka"));   // Kafka missing in Gold
        var parity = SkillParity.Check(snapshot);
        Assert.Equal((2, 1), (parity.Checked, parity.Mismatched));
        Assert.Contains("Kafka", parity.Examples.Single());
    }
}

public class CvReadingTests
{
    public static byte[] Pdf(params string[] lines)
    {
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var i = 0; i < lines.Length; i++)
            page.AddText(lines[i], 10, new PdfPoint(40, 800 - 14 * i), font);
        return builder.Build();
    }

    public static readonly string[] DataEngineerCv =
    [
        "Nguyen Van A - Data Engineer",
        "Five years building batch and streaming data pipelines.",
        "Built Kafka streaming pipelines into a lakehouse with Spark and Python.",
        "Orchestrated jobs with Airflow; modelled the warehouse with dbt.",
        "Tools: Python, Spark, Kafka, Airflow, AWS.",
    ];

    [Fact]
    public void The_text_of_a_pdf_cv_is_read_in_order()
    {
        var text = CvText.Extract(Pdf(DataEngineerCv));
        Assert.Contains("Kafka streaming pipelines", text);
        Assert.True(text.IndexOf("Nguyen", StringComparison.Ordinal) < text.IndexOf("Tools", StringComparison.Ordinal));
    }

    [Fact]
    public void Files_without_readable_text_are_refused_with_a_reason()
    {
        Assert.Contains("not a PDF", Assert.Throws<CvRejectedException>(() => CvText.Extract("hello"u8.ToArray())).Message);
        Assert.Contains("No text", Assert.Throws<CvRejectedException>(() => CvText.Extract(Pdf("Short"))).Message);
        var broken = "%PDF-1.7 broken"u8.ToArray();
        Assert.Contains("could not be read", Assert.Throws<CvRejectedException>(() => CvText.Extract(broken)).Message);
    }

    [Fact]
    public void A_cv_is_embedded_from_its_title_and_skills_or_whole_without_a_title()
    {
        Assert.Equal("Data Engineer\nSkills: Python, SQL", CvQuery.For("Data Engineer", ["Python", "SQL"], "whole text"));
        Assert.Equal("Data Engineer", CvQuery.For("Data Engineer", [], "whole text"));
        Assert.Equal("whole text", CvQuery.For(null, ["Python"], "whole text"));
    }

    [Fact]
    public void A_long_cv_is_cut_into_model_sized_pieces_at_spaces()
    {
        var text = string.Join(" ", Enumerable.Repeat("pipeline", 700));   // 6,299 characters
        var chunks = CvEmbedder.Chunks(text, BedrockEmbeddingClient.MaxChars).ToList();
        Assert.All(chunks, c => Assert.True(c.Length <= BedrockEmbeddingClient.MaxChars));
        Assert.All(chunks, c => Assert.DoesNotContain("pipelinepipeline", c));
        Assert.Equal(text.Replace(" ", ""), string.Concat(chunks).Replace(" ", ""));
    }
}

public class EmbeddingTests
{
    private static readonly GoldJob[] Jobs =
    [
        Gold.Job("a", "Data Engineer", "Data Engineer", ["Python"], "Python pipelines"),
        Gold.Job("b", "Backend Engineer", "Backend Engineer", ["Go"], "Go services"),
    ];

    [Fact]
    public async Task Only_postings_whose_text_is_new_are_sent_to_the_model()
    {
        var client = new FakeEmbeddingClient();
        var embedder = new JobEmbedder(client, NullLogger<JobEmbedder>.Instance);
        var (first, stats) = await embedder.EmbedAsync(Jobs, null, null, default);
        Assert.Equal((2, 2, 0), (stats.Postings, stats.Embedded, stats.Reused));

        var edited = Jobs.Append(Gold.Job("c", "ML Engineer", "ML / AI Engineer", ["PyTorch"])).ToList();
        var (second, again) = await embedder.EmbedAsync(edited, first, null, default);
        Assert.Equal((3, 1, 2), (again.Postings, again.Embedded, again.Reused));
        Assert.Equal(3, client.Texts);
        Assert.Equal(3, second.Vectors.Count);

        // A cache of another model is not reused.
        var (_, other) = await embedder.EmbedAsync(Jobs, new EmbeddingSet("other-model", first.Vectors.ToDictionary()), null, default);
        Assert.Equal(2, other.Embedded);
    }

    [Fact]
    public async Task The_time_budget_keeps_what_is_done_and_engineering_postings_go_first()
    {
        var client = new FakeEmbeddingClient();
        var sales = Enumerable.Range(0, 100).Select(i => Gold.Job($"a{i:000}", $"Sales {i}", null!, []));
        var jobs = sales.Append(Gold.Job("z", "Data Engineer", "Data Engineer", ["Python"])).ToList();
        // One token per minute: the second batch is due far beyond the budget, so only the first is sent.
        var embedder = new JobEmbedder(client, NullLogger<JobEmbedder>.Instance, 1, TimeSpan.FromMinutes(7));
        var (set, stats) = await embedder.EmbedAsync(jobs, null, null, default);
        Assert.Equal((101, 96, 5), (stats.Postings, stats.Embedded, stats.Remaining));
        Assert.Contains(EmbeddingText.Hash(EmbeddingText.For(jobs[^1])), set.Vectors.Keys);   // has a role family

        // The next export continues from the cache.
        var (rest, after) = await embedder.EmbedAsync(jobs, set, null, default);
        Assert.Equal((5, 96, 0), (after.Embedded, after.Reused, after.Remaining));
        Assert.Equal(101, rest.Vectors.Count);
    }

    [Fact]
    public async Task A_model_failure_leaves_postings_without_vectors_instead_of_failing_the_export()
    {
        var embedder = new JobEmbedder(new FakeEmbeddingClient { Fail = true }, NullLogger<JobEmbedder>.Instance);
        var (set, stats) = await embedder.EmbedAsync(Jobs, null, null, default);
        Assert.Empty(set.Vectors);
        Assert.Equal(2, stats.Remaining);
    }

    [Fact]
    public async Task The_embeddings_file_round_trips()
    {
        var set = new EmbeddingSet("m", Jobs.Select(EmbeddingText.For)
            .ToDictionary(EmbeddingText.Hash, FakeEmbeddingClient.Vector));
        using var file = new MemoryStream();
        await set.WriteAsync(file, default);
        file.Position = 0;
        var read = EmbeddingSet.Read(file);
        Assert.Equal("m", read.Model);
        Assert.Equal(set.Vectors.Keys.Order(), read.Vectors.Keys.Order());
        Assert.All(set.Vectors, kv => Assert.Equal(kv.Value, read.Vectors[kv.Key]));
    }

    [Fact]
    public void The_hash_follows_the_text_a_posting_is_embedded_from()
    {
        var job = Jobs[0];
        Assert.Equal(EmbeddingText.Hash(EmbeddingText.For(job)), EmbeddingText.Hash(EmbeddingText.For(job with { })));
        Assert.NotEqual(EmbeddingText.Hash(EmbeddingText.For(job)),
            EmbeddingText.Hash(EmbeddingText.For(job with { Title = "Senior Data Engineer" })));
        // Being seen again is not a new text: no new vector every night.
        Assert.Equal(EmbeddingText.Hash(EmbeddingText.For(job)),
            EmbeddingText.Hash(EmbeddingText.For(job with { LastSeenAt = job.LastSeenAt.AddDays(1) })));
        Assert.True(EmbeddingText.For(job with { Description = new string('x', 5000) }).Length <= BedrockEmbeddingClient.MaxChars);
    }

    [Fact]
    public void The_cv_function_calls_the_api_function_with_an_http_api_event()
    {
        var json = JsonSerializer.Serialize(LambdaCvMatcher.Event(LambdaCvMatcher.Path, """{"text":"x"}"""));
        using var e = JsonDocument.Parse(json);
        Assert.Equal("2.0", e.RootElement.GetProperty("version").GetString());
        Assert.Equal(LambdaCvMatcher.Path, e.RootElement.GetProperty("rawPath").GetString());
        Assert.Equal("POST", e.RootElement.GetProperty("requestContext").GetProperty("http").GetProperty("method").GetString());
        Assert.False(e.RootElement.GetProperty("isBase64Encoded").GetBoolean());
    }
}

public class CvBudgetTests
{
    /// <summary>Answers UpdateItem and records it; every other call fails.</summary>
    public class DynamoStub : System.Reflection.DispatchProxy
    {
        public UpdateItemRequest? Last;
        public Exception? Fail;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            Last = (UpdateItemRequest)args![0]!;
            return Fail is null ? Task.FromResult(new UpdateItemResponse()) : Task.FromException<UpdateItemResponse>(Fail);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static (DynamoCvBudget Budget, DynamoStub Stub) Create(int limit)
    {
        var dynamo = System.Reflection.DispatchProxy.Create<IAmazonDynamoDB, DynamoStub>();
        // 01:30 in Vietnam is still the previous UTC day.
        var clock = new Clock(new DateTimeOffset(2026, 12, 1, 1, 30, 0, TimeSpan.FromHours(7)));
        return (new DynamoCvBudget(dynamo, "usage", limit, clock), (DynamoStub)(object)dynamo);
    }

    [Fact]
    public async Task One_conditional_update_checks_and_counts_the_utc_day()
    {
        var (budget, stub) = Create(200);
        Assert.True(await budget.TryTakeAsync(default));
        Assert.Equal("2026-11-30", stub.Last!.Key["day"].S);
        Assert.Equal("200", stub.Last.ExpressionAttributeValues[":limit"].N);
        Assert.Contains("uploads < :limit", stub.Last.ConditionExpression);
        Assert.Equal(TimeSpan.FromHours(5.5), budget.UntilReset);
    }

    [Fact]
    public async Task A_used_up_day_is_false_and_an_outage_is_not_mistaken_for_one()
    {
        var (budget, stub) = Create(200);
        stub.Fail = new ConditionalCheckFailedException("limit");
        Assert.False(await budget.TryTakeAsync(default));
        stub.Fail = new AmazonDynamoDBException("down");
        await Assert.ThrowsAsync<AmazonDynamoDBException>(() => budget.TryTakeAsync(default));
    }

    [Fact]
    public async Task A_limit_of_zero_switches_matching_off()
    {
        var (budget, stub) = Create(0);
        Assert.False(await budget.TryTakeAsync(default));
        Assert.Null(stub.Last);
    }
}

[Collection(PostgresCollection.Name)]
public class CvMatchApiTests(PostgresFixture postgres)
{
    private async Task<HttpClient> ClientAsync(FakeEmbeddingClient? model = null, ICvBudget? budget = null)
    {
        var connection = await postgres.NewDatabaseAsync();
        var day = new DateOnly(2026, 11, 26);
        var snapshot = Gold.Snapshot("run-1", day,
            Gold.Job("stream", "Senior Data Engineer", "Data Engineer", ["Kafka", "Python", "Spark"],
                "Build Kafka streaming pipelines with Spark and Python", remote: true),
            Gold.Job("batch", "Data Engineer", "Data Engineer", ["Airflow", "Python", "SQL", "Snowflake"],
                "Batch pipelines in Airflow and SQL on Snowflake"),
            Gold.Job("web", "Frontend Engineer", "Frontend Engineer", ["React", "TypeScript"],
                "React and TypeScript user interfaces"),
            // The same job listed for another city: shown once.
            Gold.Job("batch2", "Data Engineer", "Data Engineer", ["Airflow", "Python", "SQL", "Snowflake"],
                "Batch pipelines in Airflow and SQL on Snowflake, Berlin") with { Company = "Acme batch" },
            Gold.Job("go", "Backend Engineer", "Backend Engineer", ["Go", "PostgreSQL"], "Go services on PostgreSQL"));
        var embeddings = new EmbeddingSet("fake", snapshot.Jobs.Select(EmbeddingText.For)
            .ToDictionary(EmbeddingText.Hash, FakeEmbeddingClient.Vector));
        await using (var db = new RadarDbContext(Database.Options(connection)))
            await new PostgresLoader(db, NullLogger<PostgresLoader>.Instance).LoadAsync(snapshot, embeddings, false, default);

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("ConnectionStrings:Radar", connection);
            b.UseSetting("Database:MigrateOnStartup", "false");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IEmbeddingClient>(model ?? new FakeEmbeddingClient());
                if (budget is not null) s.AddSingleton(budget);
            });
        });
        return factory.CreateClient();
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, byte[] pdf, string type = "application/pdf")
    {
        var content = new ByteArrayContent(pdf);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return await client.PostAsync("/api/cv/match", content);
    }

    [DockerFact]
    public async Task A_cv_gets_ranked_postings_and_the_skills_it_lacks()
    {
        var client = await ClientAsync();
        var response = await Upload(client, CvReadingTests.Pdf(CvReadingTests.DataEngineerCv));
        response.EnsureSuccessStatusCode();
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        // Ordinal order, as the pipeline sorts skills (upper case first).
        Assert.Equal(["AWS", "Airflow", "Kafka", "Python", "Spark", "dbt"],
            body.GetProperty("cvSkills").EnumerateArray().Select(s => s.GetString()));
        var jobs = body.GetProperty("jobs").EnumerateArray().ToList();
        Assert.Equal("Senior Data Engineer", jobs[0].GetProperty("title").GetString());   // closest by meaning and skills
        Assert.Equal(["Kafka", "Python", "Spark"], jobs[0].GetProperty("matchedSkills").EnumerateArray().Select(s => s.GetString()));
        Assert.Empty(jobs[0].GetProperty("missingSkills").EnumerateArray());
        var batch = jobs.Single(j => j.GetProperty("title").GetString() == "Data Engineer");
        Assert.Equal(["SQL", "Snowflake"], batch.GetProperty("missingSkills").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(1, batch.GetProperty("sameTitle").GetInt32());
        var sql = body.GetProperty("missing").EnumerateArray().Single(g => g.GetProperty("skill").GetString() == "SQL");
        Assert.Equal(1, sql.GetProperty("jobs").GetInt32());                  // counted once, not per city
        Assert.Equal((5, 5), (body.GetProperty("activeJobs").GetInt32(), body.GetProperty("jobsWithVectors").GetInt32()));

        var remoteOnly = await (await client.PostAsync("/api/cv/match?remote=true",
                new ByteArrayContent(CvReadingTests.Pdf(CvReadingTests.DataEngineerCv))
                    { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["Senior Data Engineer"], remoteOnly.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("title").GetString()));
    }

    [DockerFact]
    public async Task The_model_gets_the_title_and_skills_not_the_name_or_contact()
    {
        var model = new FakeEmbeddingClient();
        var client = await ClientAsync(model);
        (await Upload(client, CvReadingTests.Pdf(["Alex Example", "alex@example.com", "Junior Data Engineer", "Experience",
            "Junior Data Engineer, Sample Retail", "Jan 2025 - Present", "Python and Kafka pipelines for the sales team.",
            "Reports and alerts for the operations team, and a small data catalogue for the analysts.",
            "Weekly reviews with the business, and documentation of every table that was published."]))).EnsureSuccessStatusCode();
        Assert.Equal(["Junior Data Engineer\nSkills: Kafka, Python"], model.Sent);
    }

    [DockerFact]
    public async Task The_same_file_again_costs_no_second_model_call()
    {
        var model = new FakeEmbeddingClient();
        var client = await ClientAsync(model);
        var pdf = CvReadingTests.Pdf(CvReadingTests.DataEngineerCv);
        var first = await (await Upload(client, pdf)).Content.ReadAsStringAsync();
        var second = await (await Upload(client, pdf)).Content.ReadAsStringAsync();
        Assert.Equal(first, second);
        Assert.Equal(1, model.Calls);
    }

    [DockerFact]
    public async Task An_unavailable_model_is_503_and_too_many_uploads_are_429()
    {
        var client = await ClientAsync(new FakeEmbeddingClient { Fail = true });
        var pdf = CvReadingTests.Pdf(CvReadingTests.DataEngineerCv);
        for (var i = 0; i < CvEndpoints.RequestsPerMinute; i++)
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Upload(client, pdf)).StatusCode);
        var limited = await Upload(client, pdf);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        // Only uploads are limited.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    [DockerFact]
    public async Task Skills_are_searched_through_the_index_with_unchanged_results()
    {
        var connection = await postgres.NewDatabaseAsync();
        var jobs = Enumerable.Range(0, 400).Select(i => Gold.Job($"j{i:000}", $"Engineer {i}", "Data Engineer", ["Python"],
            $"Python and SQL work number {i} " + new string('x', i))).ToArray();
        await using var db = new RadarDbContext(Database.Options(connection));
        await new PostgresLoader(db, NullLogger<PostgresLoader>.Instance)
            .LoadAsync(Gold.Snapshot("run-index", new DateOnly(2026, 11, 26), jobs), false, default);
        var text = "Python and SQL";
        var match = await new CvMatchService(db, new SkillDictionary(db))
            .MatchAsync(new CvMatchRequest(text, FakeEmbeddingClient.Vector(text)), default);
        Assert.Equal(10, match.Jobs.Count);
        // The setting belongs to that one transaction.
        Assert.Equal("on", (await db.Database.SqlQueryRaw<string>(
            "SELECT current_setting('enable_seqscan') AS \"Value\"").ToListAsync()).Single());
    }

    [DockerFact]
    public async Task Waking_the_cv_function_costs_nothing()
    {
        var model = new FakeEmbeddingClient();
        var budget = new FakeBudget { Left = 0 };
        var client = await ClientAsync(model, budget);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/cv/status")).StatusCode);
        Assert.Equal((0, 0), (model.Calls, budget.Asked));
    }

    [DockerFact]
    public async Task A_warm_up_never_stops_the_start()
    {
        await ClientAsync();   // against a loaded database it succeeds
        var services = new ServiceCollection().BuildServiceProvider();   // nothing registered: it fails
        await WarmUp.RunAsync(services, NullLogger.Instance);
    }

    [DockerFact]
    public async Task The_daily_cap_counts_model_calls_only_and_closes_when_the_counter_fails()
    {
        var model = new FakeEmbeddingClient();
        var budget = new FakeBudget { Left = 1 };
        var client = await ClientAsync(model, budget);
        var pdf = CvReadingTests.Pdf(CvReadingTests.DataEngineerCv);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, CvReadingTests.Pdf("Scan"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Upload(client, pdf)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Upload(client, pdf)).StatusCode);   // same file, from memory
        Assert.Equal(1, budget.Asked);                                             // refused and repeated files are free

        var other = CvReadingTests.Pdf([.. CvReadingTests.DataEngineerCv, "Another line"]);
        var over = await Upload(client, other);
        Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.Equal(TimeSpan.FromHours(2), over.Headers.RetryAfter?.Delta);
        Assert.Contains("00:00 UTC", await over.Content.ReadAsStringAsync());

        budget.Broken = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Upload(client, other)).StatusCode);
        Assert.Equal(1, model.Calls);
    }

    private sealed class FakeBudget : ICvBudget
    {
        public int Left;
        public int Asked;
        public bool Broken;
        public TimeSpan UntilReset => TimeSpan.FromHours(2);

        public Task<bool> TryTakeAsync(CancellationToken ct)
        {
            if (Broken) throw new Amazon.DynamoDBv2.AmazonDynamoDBException("down");
            Asked++;
            return Task.FromResult(Left-- > 0);
        }
    }

    [DockerFact]
    public async Task The_cv_function_reads_the_reply_of_the_api_function()
    {
        var client = await ClientAsync();
        var text = string.Join("\n", CvReadingTests.DataEngineerCv);
        var reply = await client.PostAsJsonAsync(LambdaCvMatcher.Path,
            new CvMatchRequest(text, FakeEmbeddingClient.Vector(text)));
        reply.EnsureSuccessStatusCode();
        var skills = await (await client.PostAsJsonAsync(LambdaCvMatcher.SkillsPath, new CvSkillsRequest(text)))
            .Content.ReadFromJsonAsync<string[]>();
        Assert.Equal(["AWS", "Airflow", "Kafka", "Python", "Spark", "dbt"], skills!);
        // What Lambda returns for an HTTP API event: the body as text inside a status envelope.
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
            { statusCode = 200, body = await reply.Content.ReadAsStringAsync(), isBase64Encoded = false });
        var match = LambdaCvMatcher.Read<CvMatchResponse>(new MemoryStream(payload));
        Assert.Equal("Senior Data Engineer", match.Jobs[0].Title);
        Assert.Equal(JobLevel.Senior, match.Jobs[0].Level);
        Assert.Equal((1, 1), (match.Jobs[0].VectorRank, match.Jobs[0].KeywordRank));
        var error = JsonSerializer.SerializeToUtf8Bytes(new { statusCode = 500, body = "boom", isBase64Encoded = false });
        Assert.Throws<InvalidOperationException>(() => LambdaCvMatcher.Read<CvMatchResponse>(new MemoryStream(error)));
    }

    [DockerFact]
    public async Task What_was_read_is_shown_and_can_be_corrected_without_a_second_model_call()
    {
        var model = new FakeEmbeddingClient();
        var client = await ClientAsync(model);
        var pdf = CvReadingTests.Pdf(["Alex Example", "Junior Data Engineer", "Hanoi, Vietnam", "Experience",
            "Junior Data Engineer, Sample Retail", "Jan 2025 - Present", .. CvReadingTests.DataEngineerCv]);
        var first = await (await Upload(client, pdf)).Content.ReadFromJsonAsync<JsonElement>();
        var read = first.GetProperty("profile");
        Assert.Equal(("Junior", "Junior Data Engineer", "Vietnam"), (read.GetProperty("level").GetString(),
            read.GetProperty("title").GetString(), read.GetProperty("country").GetString()));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("applied").GetProperty("years").ValueKind);   // read, not used
        Assert.DoesNotContain("Alex", first.GetRawText());
        double Score(JsonElement body, string title) => body.GetProperty("jobs").EnumerateArray()
            .Single(j => j.GetProperty("title").GetString() == title).GetProperty("score").GetDouble();

        var content = new ByteArrayContent(pdf) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } };
        var senior = await (await client.PostAsync("/api/cv/match?level=Senior&country=", content)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Senior", senior.GetProperty("applied").GetProperty("level").GetString());
        Assert.Equal(JsonValueKind.Null, senior.GetProperty("applied").GetProperty("country").ValueKind);
        Assert.True(Score(senior, "Senior Data Engineer") > Score(first, "Senior Data Engineer"));
        Assert.Equal(first.GetProperty("cvSkills").GetRawText(), senior.GetProperty("cvSkills").GetRawText());
        Assert.Equal(1, model.Calls);

        var bad = new ByteArrayContent(pdf) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/cv/match?country=Atlantis", bad)).StatusCode);
    }

    [DockerFact]
    public async Task Wrong_files_get_a_clear_error_and_nothing_is_matched()
    {
        var client = await ClientAsync();
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await Upload(client, CvReadingTests.Pdf(CvReadingTests.DataEngineerCv), "image/png")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Upload(client, new byte[CvText.MaxBytes + 1])).StatusCode);
        var scanned = await Upload(client, CvReadingTests.Pdf("Scan"));
        Assert.Equal(HttpStatusCode.BadRequest, scanned.StatusCode);
        Assert.Contains("No text", await scanned.Content.ReadAsStringAsync());
    }
}
