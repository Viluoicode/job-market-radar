using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Radar.Infrastructure;
using Radar.Loader;

namespace Radar.Tests;

[Collection(PostgresCollection.Name)]
public class ApiTests(PostgresFixture postgres)
{
    private async Task<HttpClient> ClientAsync()
    {
        var connection = await postgres.NewDatabaseAsync();
        await using (var db = new RadarDbContext(Database.Options(connection)))
        {
            var day = new DateOnly(2026, 11, 26);
            var jobs = Enumerable.Range(1, 6).Select(i => Gold.Job($"de{i}", i <= 3 ? "Senior Data Engineer" : "Data Engineer",
                    "Data Engineer", i % 2 == 0 ? ["Python", "SQL"] : ["Python", "Spark"],
                    description: i == 1 ? "Build Kafka streaming pipelines" : "Batch pipelines",
                    salaryMin: 140000 + i * 10000, salaryMax: 180000 + i * 10000, remote: i == 1))
                .Append(Gold.Job("be1", "Backend Engineer", "Backend Engineer", ["Go"]))
                .ToArray();
            await new PostgresLoader(db, NullLogger<PostgresLoader>.Instance)
                .LoadAsync(Gold.Snapshot("run-1", day, jobs), false, default);
        }
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("ConnectionStrings:Radar", connection);
            b.UseSetting("Database:MigrateOnStartup", "false");
        });
        return factory.CreateClient();
    }

    [DockerFact]
    public async Task Trends_rank_skills_and_are_cached_until_the_next_load()
    {
        var client = await ClientAsync();
        var first = await client.GetAsync("/api/trends?role=data-engineer&weeks=4&top=3");
        first.EnsureSuccessStatusCode();
        var body = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Data Engineer", body.GetProperty("role").GetString());
        Assert.Equal(6, body.GetProperty("postingTotal").GetInt32());
        var top = body.GetProperty("skills")[0];
        Assert.Equal(("Python", 100.0m), (top.GetProperty("skill").GetString(), top.GetProperty("sharePct").GetDecimal()));
        Assert.Equal("MISS", first.Headers.GetValues("X-Cache").Single());

        var second = await client.GetAsync("/api/trends?role=data-engineer&weeks=4&top=3");
        Assert.Equal("HIT", second.Headers.GetValues("X-Cache").Single());
    }

    [DockerFact]
    public async Task Roles_resolve_by_slug_or_prefix_and_unknown_roles_are_400()
    {
        var client = await ClientAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/trends?role=backend")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/trends?role=Data%20Engineer")).StatusCode);
        var unknown = await client.GetAsync("/api/trends?role=astronaut");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("Backend Engineer", await unknown.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/trends?weeks=0")).StatusCode);
    }

    [DockerFact]
    public async Task Salary_reports_percentiles_by_level_and_coverage()
    {
        var client = await ClientAsync();
        var body = await client.GetFromJsonAsync<JsonElement>("/api/trends/salary?role=data-engineer");
        var coverage = body.GetProperty("coverage");
        Assert.Equal((6, 6), (coverage.GetProperty("activePostings").GetInt32(), coverage.GetProperty("used").GetInt32()));
        var levels = body.GetProperty("levels").EnumerateArray().ToDictionary(l => l.GetProperty("level").GetString()!);
        Assert.Equal(3, levels["Senior"].GetProperty("postings").GetInt32());
        // Below the minimum sample a level shows its count, not percentiles.
        Assert.Equal(JsonValueKind.Null, levels["Senior"].GetProperty("median").ValueKind);
    }

    [DockerFact]
    public async Task Job_search_uses_full_text_and_filters()
    {
        var client = await ClientAsync();
        var kafka = await client.GetFromJsonAsync<JsonElement>("/api/jobs?q=kafka");
        Assert.Equal(1, kafka.GetProperty("total").GetInt32());
        Assert.Equal("Senior", kafka.GetProperty("items")[0].GetProperty("level").GetString());

        var spark = await client.GetFromJsonAsync<JsonElement>("/api/jobs?skill=spark&remote=false");
        Assert.Equal(2, spark.GetProperty("total").GetInt32());                    // de3, de5 (de1 is remote)

        var page = await client.GetFromJsonAsync<JsonElement>("/api/jobs?pageSize=2&page=2");
        Assert.Equal((7, 2), (page.GetProperty("total").GetInt32(), page.GetProperty("items").GetArrayLength()));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/jobs?pageSize=500")).StatusCode);
    }

    [DockerFact]
    public async Task Health_names_the_loaded_run()
    {
        var client = await ClientAsync();
        var health = await client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal(("ok", "run-1", 7), (health.GetProperty("status").GetString(),
            health.GetProperty("loadedRun").GetString(), health.GetProperty("activeJobs").GetInt32()));
    }
}
