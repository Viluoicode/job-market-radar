using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Radar.Web;
using Radar.Web.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Production: the API shares the site's origin (CloudFront sends /api/* and /health to it).
// Development: wwwroot/appsettings.Development.json points at the local API.
var apiBase = builder.Configuration["ApiBase"] is { Length: > 0 } configured
    ? configured
    : builder.HostEnvironment.BaseAddress;
builder.Services.AddScoped(_ => new RadarApi(new HttpClient { BaseAddress = new Uri(apiBase) }));

await builder.Build().RunAsync();
