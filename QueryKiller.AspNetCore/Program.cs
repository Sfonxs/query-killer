using Prometheus;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariables();

builder.Services
    .AddOptions<SingleStoreOptions>()
    .Bind(builder.Configuration.GetSection("SingleStore"))
    .Validate(o => !string.IsNullOrWhiteSpace(o.Host), "SingleStore:Host must be set.")
    .Validate(o => o.Port is > 0 and <= 65535, "SingleStore:Port must be 1..65535.")
    .Validate(o => o.ConnectTimeoutSeconds > 0, "SingleStore:ConnectTimeoutSeconds must be > 0.")
    .Validate(o => o.CommandTimeoutSeconds > 0, "SingleStore:CommandTimeoutSeconds must be > 0.")
    .ValidateOnStart();

builder.Services
    .AddOptions<KillerOptions>()
    .Bind(builder.Configuration.GetSection("Killer"))
    .Validate(o => o.PollIntervalSeconds >= 1, "Killer:PollIntervalSeconds must be >= 1.")
    .Validate(
        o => o.KillableStatementPrefixes is { Length: > 0 }
             && o.KillableStatementPrefixes.All(p => !string.IsNullOrWhiteSpace(p)),
        "Killer:KillableStatementPrefixes must contain at least one non-empty prefix.")
    .Validate(
        o => o.UserTimeouts.Values.All(v => v > 0),
        "Killer:UserTimeouts values must be positive integers (seconds). A timeout of 0 would kill every eligible query on the first poll.")
    .ValidateOnStart();

builder.Services.AddSingleton(provider => Metrics.NewCustomRegistry());
builder.Services.AddSingleton(provider =>
{
    var factory = Metrics.WithCustomRegistry(provider.GetRequiredService<CollectorRegistry>());
    factory.ExemplarBehavior = ExemplarBehavior.NoExemplars();
    return factory;
});
builder.Services.AddSingleton<QueryKillerMetrics>();

builder.Services.AddSingleton<ISingleStoreClient, SingleStoreClient>();
builder.Services.AddSingleton<IQueryKillerService, QueryKillerService>();
builder.Services.AddSingleton<IHostedService, QueryKillerHostedService>();

var app = builder.Build();

app.UseRouting();
app.UseMetricServer((settings) =>
{
    settings.Registry = app.Services.GetRequiredService<CollectorRegistry>();
});
app.MapGet("/", () => "ok");

app.Run();

public partial class Program { }
