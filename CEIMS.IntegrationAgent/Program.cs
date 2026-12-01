using CEIMS.IntegrationAgent;
using Microsoft.Extensions.Options;

var once = args.Contains("--once") || args.Contains("--test");
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    ContentRootPath = AppContext.BaseDirectory,
    Args = []
});
builder.Configuration.Sources.Clear();
builder.Configuration.AddJsonFile(@"G:\CEIMS\AgentConfig\appsettings.json", optional: false, reloadOnChange: false);
builder.Services.AddWindowsService(options => options.ServiceName = "CEIMSIntegrationAgent");
builder.Services.AddOptions<BioTimeOptions>().BindConfiguration("BioTime")
    .Validate(o => o.ValidUrl(), "Invalid BioTime URL or HTTP not approved.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.Username) && !string.IsNullOrWhiteSpace(o.Password), "BioTime credentials required.")
    .Validate(o => o.TimeoutSeconds is >= 5 and <= 300, "Timeout must be 5–300 seconds.")
    .ValidateOnStart();
builder.Services.AddOptions<AgentOptions>().BindConfiguration("Agent")
    .Validate(o => Path.IsPathFullyQualified(o.DataRoot), "Absolute data path required.")
    .Validate(o => o.IntervalSeconds is >= 30 and <= 86400, "Invalid interval.")
    .ValidateOnStart();
builder.Services.AddHttpClient<BioTimeClient>((services, client) =>
{
    var options = services.GetRequiredService<IOptions<BioTimeOptions>>().Value;
    client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddOptions<CloudOptions>().BindConfiguration("CEIMS")
    .Validate(o => o.Valid(), "Invalid CEIMS cloud configuration.").ValidateOnStart();
builder.Services.AddHttpClient<CloudClient>((services, client) =>
{
    var o = services.GetRequiredService<IOptions<CloudOptions>>().Value;
    if (o.Enabled) client.BaseAddress = new Uri(o.BaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddSingleton(new RunMode(once));
builder.Services.AddOptions<AttendanceOptions>().BindConfiguration("Attendance");
builder.Services.AddTransient<AttendanceSync>();
if (!once) builder.Services.AddHostedService<AttendanceWorker>();
builder.Services.AddHostedService<Worker>();
await builder.Build().RunAsync();
return Environment.ExitCode;

internal sealed record RunMode(bool Once);
