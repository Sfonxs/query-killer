using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public class QueryKillerHostedServiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Cancellation_That_Is_Not_A_Shutdown_Does_Not_End_The_Loop()
    {
        var killer = new ScriptedKillerService(poll => poll == 1 ? throw new TaskCanceledException("not a shutdown") : Task.CompletedTask);
        var (hostedService, logger) = Build(killer);

        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        await killer.WaitForPollAsync(2).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal("Unhandled exception in query-killer iteration. Will retry.", error.Message);
        Assert.IsType<TaskCanceledException>(error.Exception);
    }

    [Fact]
    public async Task Exception_Does_Not_End_The_Loop()
    {
        var killer = new ScriptedKillerService(poll => poll == 1 ? throw new InvalidOperationException("nope") : Task.CompletedTask);
        var (hostedService, logger) = Build(killer);

        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        await killer.WaitForPollAsync(2).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Shutdown_During_A_Poll_Ends_The_Loop_Without_An_Error()
    {
        var killer = new ScriptedKillerService(_ => Task.Delay(System.Threading.Timeout.Infinite, CancellationToken.None));
        var (hostedService, logger) = Build(killer);

        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        await killer.WaitForPollAsync(1).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await hostedService.StopAsync(TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains(logger.Entries, e => e.Message == "query-killer hosted service loop has stopped.");
        Assert.Equal(1, killer.Polls);
    }

    private static (QueryKillerHostedService HostedService, RecordingLogger<QueryKillerHostedService> Logger) Build(IQueryKillerService killer)
    {
        var services = new ServiceCollection()
            .AddSingleton(killer)
            .AddSingleton<ISingleStoreClient>(new FakeSingleStoreClient())
            .BuildServiceProvider();
        var logger = new RecordingLogger<QueryKillerHostedService>();
        var options = Options.Create(new KillerOptions { PollIntervalSeconds = 1 });
        return (new QueryKillerHostedService(services, logger, options), logger);
    }

    private sealed class ScriptedKillerService(Func<int, Task> onPoll) : IQueryKillerService
    {
        private readonly TaskCompletionSource[] _started = [new(), new()];
        private int _polls;

        public int Polls => _polls;

        public Task WaitForPollAsync(int poll) => _started[poll - 1].Task;

        public async Task RunOnceAsync(CancellationToken cancellationToken)
        {
            var poll = Interlocked.Increment(ref _polls);
            if (poll <= _started.Length) _started[poll - 1].TrySetResult();
            await onPoll(poll).WaitAsync(cancellationToken);
        }
    }
}
