using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Radar.Api.Endpoints;
using Radar.Api.Services;
using Radar.Infrastructure;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Radar");
if (string.IsNullOrWhiteSpace(connection))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("ConnectionStrings:Radar is required outside Development.");
    connection = Database.LocalDevelopment;
}
builder.Services.AddDbContext<RadarDbContext>(o => Database.Configure(o, connection));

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
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

var app = builder.Build();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();   // /scalar/v1
    if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RadarDbContext>().Database.MigrateAsync();
    }
}

app.MapRadar();
app.Run();

public partial class Program;
