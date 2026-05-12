using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

public class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string User { get; init; }
    public required string Password { get; init; }
    public bool DryRun { get; init; }
    public IDictionary<string, int> UserTimeouts { get; init; } = new Dictionary<string, int>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((context, config) =>
        {
            var settings = new Dictionary<string, string?>
            {
                { "SingleStore:Host", Host },
                { "SingleStore:Port", Port.ToString() },
                { "SingleStore:User", User },
                { "SingleStore:Password", Password },
                { "SingleStore:SslMode", "None" },
                { "SingleStore:AllowPublicKeyRetrieval", "true" },
                { "Killer:PollIntervalSeconds", "60" }, // long, we trigger RunOnce manually
                { "Killer:DryRun", DryRun ? "true" : "false" },
            };

            var i = 0;
            foreach (var entry in UserTimeouts)
            {
                settings[$"Killer:UserTimeouts:{entry.Key}"] = entry.Value.ToString();
                i++;
            }

            config.AddInMemoryCollection(settings);
        });
    }
}
