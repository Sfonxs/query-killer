using System.Diagnostics;
using Microsoft.Extensions.Options;

internal sealed class QueryKillerService : IQueryKillerService
{
    private readonly ILogger<QueryKillerService> _logger;
    private readonly ISingleStoreClient _client;
    private readonly KillerOptions _options;
    private readonly QueryKillerMetrics _metrics;

    public QueryKillerService(
        ILogger<QueryKillerService> logger,
        ISingleStoreClient client,
        IOptions<KillerOptions> options,
        QueryKillerMetrics metrics)
    {
        _logger = logger;
        _client = client;
        _options = options.Value;
        _metrics = metrics;
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<ProcessListEntry> entries;
        long ownConnectionId;

        try
        {
            ownConnectionId = await _client.GetOwnConnectionIdAsync(cancellationToken).ConfigureAwait(false);
            entries = await _client.GetProcessListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.DbConnectionErrors.Inc();
            _metrics.Polls.WithLabels("error").Inc();
            _metrics.PollDurationSeconds.Observe(stopwatch.Elapsed.TotalSeconds);
            _logger.LogError(ex, "Failed to fetch SHOW PROCESSLIST from SingleStore.");
            return;
        }

        _metrics.ProcessListSize.Set(entries.Count);

        var eligiblePerUser = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var user in _options.UserTimeouts.Keys)
        {
            eligiblePerUser[user] = 0;
        }

        var victims = new List<ProcessListEntry>();
        foreach (var entry in entries)
        {
            if (entry.Id == ownConnectionId) continue;
            if (!_options.UserTimeouts.TryGetValue(entry.User, out var timeoutSeconds)) continue;
            if (!string.Equals(entry.Command, "Query", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(entry.Info)) continue;
            if (!SqlStatementClassifier.StartsWithAny(entry.Info, _options.KillableStatementPrefixes)) continue;

            eligiblePerUser[entry.User] = eligiblePerUser.GetValueOrDefault(entry.User) + 1;

            if (entry.TimeSeconds < timeoutSeconds) continue;

            victims.Add(entry);
        }

        foreach (var user in eligiblePerUser)
        {
            _metrics.EligibleQueries.WithLabels(user.Key).Set(user.Value);
        }

        foreach (var victim in victims)
        {
            await KillVictimAsync(victim, cancellationToken).ConfigureAwait(false);
        }

        stopwatch.Stop();
        _metrics.PollDurationSeconds.Observe(stopwatch.Elapsed.TotalSeconds);
        _metrics.Polls.WithLabels("success").Inc();
    }

    private async Task KillVictimAsync(ProcessListEntry victim, CancellationToken cancellationToken)
    {
        var dryRunLabel = _options.DryRun ? "true" : "false";

        var truncatedInfo = TruncateForLog(victim.Info, 500);

        if (_options.DryRun)
        {
            _logger.LogWarning(
                "[DryRun] Would kill query Id={Id} User={User} Time={Time}s Db={Db} Host={Host} Info=\"{Info}\"",
                victim.Id, victim.User, victim.TimeSeconds, victim.Db ?? "-", victim.Host, truncatedInfo);
            _metrics.Kills.WithLabels(victim.User, dryRunLabel).Inc();
            _metrics.KilledQueryAgeSeconds.WithLabels(victim.User).Observe(victim.TimeSeconds);
            return;
        }

        try
        {
            await _client.KillQueryAsync(victim.Id, cancellationToken).ConfigureAwait(false);
            _logger.LogWarning(
                "Killed query Id={Id} User={User} Time={Time}s Db={Db} Host={Host} Info=\"{Info}\"",
                victim.Id, victim.User, victim.TimeSeconds, victim.Db ?? "-", victim.Host, truncatedInfo);
            _metrics.Kills.WithLabels(victim.User, dryRunLabel).Inc();
            _metrics.KilledQueryAgeSeconds.WithLabels(victim.User).Observe(victim.TimeSeconds);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.KillFailures.WithLabels(victim.User).Inc();
            _logger.LogError(ex,
                "Failed to KILL QUERY {Id} for User={User} Time={Time}s.",
                victim.Id, victim.User, victim.TimeSeconds);
        }
    }

    private static string TruncateForLog(string? info, int max)
    {
        if (string.IsNullOrEmpty(info)) return string.Empty;
        var collapsed = info.Replace('\n', ' ').Replace('\r', ' ');
        return collapsed.Length <= max ? collapsed : collapsed[..max] + "...";
    }
}
