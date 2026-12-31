using System.Diagnostics;
using Microsoft.Extensions.Options;

internal sealed class QueryKillerService : IQueryKillerService
{
    // Throttle DB-connection error logs so a sustained outage produces at most one log entry every 1 minutes
    // (instead of one per poll). The metric query_killer_db_connection_errors_total still ticks every poll.
    private static readonly TimeSpan ConnectionErrorLogCooldown = TimeSpan.FromMinutes(1);

    private readonly ILogger<QueryKillerService> _logger;
    private readonly ISingleStoreClient _client;
    private readonly KillerOptions _options;
    private readonly QueryKillerMetrics _metrics;

    private DateTime? _lastConnectionErrorLogUtc;
    private int _consecutiveConnectionFailures;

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

        try
        {
            await PollAsync(cancellationToken).ConfigureAwait(false);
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

            _consecutiveConnectionFailures++;
            var now = DateTime.UtcNow;
            if (_lastConnectionErrorLogUtc is null || now - _lastConnectionErrorLogUtc.Value >= ConnectionErrorLogCooldown)
            {
                _logger.LogError(
                    ex,
                    "Failed to fetch SHOW PROCESSLIST from SingleStore (consecutive failures: {ConsecutiveFailures}). Suppressing further error logs for {Cooldown}.",
                    _consecutiveConnectionFailures, ConnectionErrorLogCooldown);
                _lastConnectionErrorLogUtc = now;
            }
            return;
        }

        if (_consecutiveConnectionFailures > 0)
        {
            _logger.LogInformation(
                "SingleStore connection recovered after {ConsecutiveFailures} consecutive failures.",
                _consecutiveConnectionFailures);
            _consecutiveConnectionFailures = 0;
            _lastConnectionErrorLogUtc = null;
        }

        stopwatch.Stop();
        _metrics.PollDurationSeconds.Observe(stopwatch.Elapsed.TotalSeconds);
        _metrics.Polls.WithLabels("success").Inc();
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        var ownConnectionId = await _client.GetOwnConnectionIdAsync(cancellationToken).ConfigureAwait(false);
        var entries = await _client.GetProcessListAsync(cancellationToken).ConfigureAwait(false);

        _metrics.ProcessListSize.Set(entries.Count);

        var eligiblePerUser = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var user in _options.UserTimeouts.Keys)
        {
            eligiblePerUser[user] = 0;
        }

        var victims = new List<ProcessListEntry>();
        var unclear = new List<ProcessListEntry>();
        foreach (var entry in entries)
        {
            if (entry.Id == ownConnectionId) continue;
            if (!_options.UserTimeouts.TryGetValue(entry.User, out var timeoutSeconds)) continue;
            // Execute: a statement prepared on the server.
            if (!string.Equals(entry.Command, "Query", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(entry.Command, "Execute", StringComparison.OrdinalIgnoreCase)) continue;
            var killable = IsKillable(entry.Info);
            if (killable == false) continue;

            eligiblePerUser[entry.User] = eligiblePerUser.GetValueOrDefault(entry.User) + 1;

            if (entry.TimeSeconds < timeoutSeconds) continue;

            (killable == true ? victims : unclear).Add(entry);
        }

        foreach (var user in eligiblePerUser)
        {
            _metrics.EligibleQueries.WithLabels(user.Key).Set(user.Value);
        }

        foreach (var victim in victims)
        {
            await KillVictimAsync(victim, cancellationToken).ConfigureAwait(false);
        }

        if (unclear.Count == 0) return;

        // The first 100 bytes didn't show what these are, so look at more of them.
        var statements = await _client.GetStatementsAsync(unclear.Select(e => e.Id), cancellationToken).ConfigureAwait(false);
        var reads = unclear.Where(e => IsKillable(statements.GetValueOrDefault(e.Id)) == true).ToList();
        if (reads.Count == 0) return;

        // Their connections may have moved on since the first list. Only kill what still runs, and so is what we looked at.
        var current = await _client.GetProcessListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var read in reads)
        {
            if (current.Any(c => c.Id == read.Id && c.User == read.User && c.Command == read.Command && c.Info == read.Info
                && c.TimeSeconds >= read.TimeSeconds))
            {
                await KillVictimAsync(read, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool? IsKillable(string? statement) => SqlStatementClassifier.IsKillable(statement, _options.KillableStatementPrefixes);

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
