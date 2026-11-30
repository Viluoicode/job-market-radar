using System.Text.Json.Serialization;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.Lambda;
using Amazon.Runtime;
using Microsoft.EntityFrameworkCore;
using Radar.Api.Endpoints;
using Radar.Api.Services;
using Radar.Infrastructure;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// On AWS Lambda (behind a function URL) requests arrive as Lambda events; elsewhere this does nothing.
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);

// One codebase, two functions on AWS (ADR 004):
//   api - in the VPC, reads Postgres: the public read endpoints and the internal half of a CV match;
//   cv  - outside the VPC, calls Bedrock: reads the PDF, embeds it, then invokes "api" for the match.
// Locally ("all", the default) one process does both.
var mode = builder.Configuration["Radar:Mode"] ?? "all";
if (mode is not ("api" or "cv" or "all"))
    throw new InvalidOperationException($"Radar:Mode must be api, cv or all, not '{mode}'.");
var withDatabase = mode is "api" or "all";
var withCv = mode is "cv" or "all";
var region = builder.Configuration["AWS_REGION"] ?? "ap-southeast-1";

if (withDatabase)
{
    var connection = builder.Configuration.GetConnectionString("Radar");
    if (string.IsNullOrWhiteSpace(connection))
    {
        if (!builder.Environment.IsDevelopment())
            throw new InvalidOperationException("ConnectionStrings:Radar is required outside Development.");
        connection = Database.LocalDevelopment;
    }
    if (builder.Configuration.GetValue<bool>("Database:IamAuth"))
    {
        // RDS: sign in as the read-only API role with an IAM token; no password exists for it.
        var dataSource = Database.IamDataSource(connection, region);
        builder.Services.AddDbContext<RadarDbContext>(o => Database.Configure(o, dataSource));
    }
    else
    {
        builder.Services.AddDbContext<RadarDbContext>(o => Database.Configure(o, connection));
    }

    // Redis when configured (shared by every instance), otherwise an in-process cache.
    var redis = builder.Configuration.GetConnectionString("Redis");
    if (string.IsNullOrWhiteSpace(redis))
        builder.Services.AddDistributedMemoryCache();
    else
        builder.Services.AddStackExchangeRedisCache(o => { o.Configuration = redis; o.InstanceName = "radar:"; });

    builder.Services.AddScoped<Roles>();
    builder.Services.AddScoped<TrendService>();
    builder.Services.AddScoped<SalaryService>();
    builder.Services.AddScoped<JobSearchService>();
    builder.Services.AddScoped<ResponseCache>();
    builder.Services.AddScoped<SkillDictionary>();
    builder.Services.AddScoped<CvMatchService>();
}

if (withCv)
{
    builder.Services.AddMemoryCache();
    builder.Services.AddCvRateLimit();
    builder.Services.AddSingleton<IEmbeddingClient>(_ => new BedrockEmbeddingClient(region));
    builder.Services.AddSingleton<CvEmbedder>();
    var usageTable = builder.Configuration["Cv:UsageTable"];
    if (mode == "cv" && string.IsNullOrWhiteSpace(usageTable))
        throw new InvalidOperationException("Cv:UsageTable is required in cv mode: uploads are paid model calls.");
    if (string.IsNullOrWhiteSpace(usageTable))
    {
        builder.Services.AddSingleton<ICvBudget, UnlimitedCvBudget>();
    }
    else
    {
        var dailyLimit = builder.Configuration.GetValue("Cv:DailyLimit", 0);   // unset means closed
        builder.Services.AddSingleton<IAmazonDynamoDB>(_ => new AmazonDynamoDBClient(new AmazonDynamoDBConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(region),
            RetryMode = RequestRetryMode.Standard, MaxErrorRetry = 2, Timeout = TimeSpan.FromSeconds(3),
        }));
        builder.Services.AddSingleton<ICvBudget>(sp => new DynamoCvBudget(sp.GetRequiredService<IAmazonDynamoDB>(),
            usageTable, dailyLimit, TimeProvider.System));
    }
    if (mode == "cv")
    {
        var apiFunction = builder.Configuration["Cv:ApiFunction"]
                          ?? throw new InvalidOperationException("Cv:ApiFunction is required in cv mode.");
        builder.Services.AddSingleton<IAmazonLambda>(_ => new AmazonLambdaClient(RegionEndpoint.GetBySystemName(region)));
        builder.Services.AddSingleton<ICvMatcher>(sp => new LambdaCvMatcher(sp.GetRequiredService<IAmazonLambda>(), apiFunction));
    }
    else
    {
        builder.Services.AddScoped<ICvMatcher, InProcessCvMatcher>();
    }
}

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
// In production the site and the API share one origin behind CloudFront, so no CORS is needed. Locally the
// Blazor dev server runs on its own port.
builder.Services.AddCors(o => o.AddPolicy("dev-web", p => p
    .WithOrigins(builder.Configuration["DevWebOrigin"] ?? "http://localhost:5185")
    .WithMethods("GET", "POST").WithHeaders("content-type", "x-amz-content-sha256")));

var app = builder.Build();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.UseCors("dev-web");
    app.MapOpenApi();
    app.MapScalarApiReference();   // /scalar/v1
    if (withDatabase && app.Configuration.GetValue("Database:MigrateOnStartup", true))
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RadarDbContext>().Database.MigrateAsync();
    }
}

if (withDatabase)
{
    app.MapRadar();
    app.MapInternalCv();
}
if (withCv)
{
    app.UseRateLimiter();
    app.MapCv();
}

// On Lambda by default; Radar:WarmUp=true tries it elsewhere.
if (mode == "api" && app.Configuration.GetValue("Radar:WarmUp",
        Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME") is not null))
    await WarmUp.RunAsync(app.Services, app.Logger);
app.Run();

public partial class Program;
