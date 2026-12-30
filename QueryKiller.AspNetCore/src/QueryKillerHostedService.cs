using Microsoft.Extensions.Options;

public class QueryKillerHostedService : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<QueryKillerHostedService> _logger;
    private readonly TimeSpan _pollInterval;
    private Task? _worker;
    private readonly CancellationTokenSource _cts = new();

    public QueryKillerHostedService(
        IServiceProvider services,
        ILogger<QueryKillerHostedService> logger,
        IOptions<KillerOptions> killerOptions)
    {
        _services = services;
        _logger = logger;
        var seconds = Math.Max(1, killerOptions.Value.PollIntervalSeconds);
        _pollInterval = TimeSpan.FromSeconds(seconds);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting query-killer hosted service with poll interval {Interval}.", _pollInterval);
        _worker = Task.Run(() => RunLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping query-killer hosted service...");
        _cts.Cancel();
        if (_worker != null)
        {
            try { await _worker.ConfigureAwait(false); } catch { /* swallow */ }
        }

        // Close the SingleStore connection eagerly so the disconnect is observed before the host
        // disposes the singleton. Resolved from the root provider since this is a singleton.
        try
        {
            var client = _services.GetRequiredService<ISingleStoreClient>();
            await client.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while closing SingleStore client during shutdown.");
        }
    }

    private async Task RunLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using (var scope = _services.CreateScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<IQueryKillerService>();
                try
                {
                    await service.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unhandled exception in query-killer iteration. Will retry.");
                }
            }

            try
            {
                await Task.Delay(_pollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("query-killer hosted service loop has stopped.");
    }
}
