using Prometheus;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariables();

builder.Services.Configure<SingleStoreOptions>(builder.Configuration.GetSection("SingleStore"));
builder.Services.Configure<KillerOptions>(builder.Configuration.GetSection("Killer"));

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
