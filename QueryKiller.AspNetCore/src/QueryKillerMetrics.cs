using Prometheus;

public sealed class QueryKillerMetrics
{
    public Gauge Info { get; }
    public Counter Polls { get; }
    public Histogram PollDurationSeconds { get; }
    public Gauge ProcessListSize { get; }
    public Gauge EligibleQueries { get; }
    public Counter Kills { get; }
    public Counter KillFailures { get; }
    public Histogram KilledQueryAgeSeconds { get; }
    public Counter DbConnectionErrors { get; }

    public QueryKillerMetrics(MetricFactory metricFactory)
    {
        // Self-documenting info metric. Carries the full service description in its HELP text so any
        // consumer scraping /metrics — including AI agents — can understand what this service does
        // and how every other query_killer_* metric below should be interpreted, without needing the
        // README. Always 1.
        Info = metricFactory.CreateGauge(
            "query_killer_info",
            "Query Killer: a self-hosted per-user query timeout enforcer for SingleStore (also works against MySQL). " +
            "SingleStore's free and self-managed editions do not expose per-user execution-time limits, so a single runaway analytics SELECT from one application can monopolise the cluster and impact every other workload sharing it. " +
            "This service fills that gap. Every Killer.PollIntervalSeconds (default 5s) it runs SHOW PROCESSLIST against the configured cluster and, for each row, decides whether the query should be killed using these rules: " +
            "(a) the row's connection is not the killer's own (it never kills itself); " +
            "(b) the User is present in the Killer.UserTimeouts map (users not in the map are never touched); " +
            "(c) the Command is 'Query', or 'Execute' for a statement prepared on the server (so 'Sleep', 'Daemon', 'Connect', etc. are ignored); " +
            "(d) the Info (the actual SQL, with leading comments, whitespace and opening brackets stripped) starts with one of Killer.KillableStatementPrefixes (default ['SELECT', 'WITH'], so INSERT / UPDATE / UPSERT / DELETE / DDL are never killed by default), and if that is WITH, a SELECT follows its common table expressions (so WITH ... INSERT / UPDATE / DELETE / REPLACE are never killed); " +
            "(e) the Time (seconds since the query started) is >= the user's configured timeout. " +
            "SHOW PROCESSLIST cuts the Info at 100 bytes: when that is too short to decide (d) for a query over its timeout, the service looks at up to 100,000 characters of it in information_schema.PROCESSLIST, and leaves the query alone if that doesn't settle it either. " +
            "Each match is killed with KILL QUERY <id>, which terminates the running statement but leaves the client connection alive so the application sees a clean error instead of being disconnected. " +
            "When Killer.DryRun=true the service runs the full decision pipeline and emits the same metrics (with dry_run=\"true\" on query_killer_kills_total) but skips the actual KILL — used for safe rollout. " +
            "All other query_killer_* metrics on this endpoint describe the health, throughput, and effect of this poll/kill loop. Always 1.");
        Info.Set(1);

        Polls = metricFactory.CreateCounter(
            "query_killer_polls_total",
            "Total number of poll cycles run by the Query Killer loop, where one cycle = one SHOW PROCESSLIST + filter + (optionally) KILL QUERY pass. " +
            "The 'result' label is 'success' if SHOW PROCESSLIST returned and the cycle ran end-to-end, or 'error' if fetching the processlist failed (network, auth, command timeout, etc.). " +
            "A flat 'success' line at rate ~= 1/Killer.PollIntervalSeconds means the killer is alive and watching the cluster; a non-zero rate of 'error' means the killer cannot see the cluster and no enforcement is happening for the duration of the outage (correlate with query_killer_db_connection_errors_total).",
            new CounterConfiguration { LabelNames = ["result"] });

        PollDurationSeconds = metricFactory.CreateHistogram(
            "query_killer_poll_duration_seconds",
            "Wall-clock duration of one Query Killer poll cycle, including the SHOW PROCESSLIST round-trip, the in-process filtering, and any KILL QUERY commands issued in that cycle. " +
            "Sampled even when the cycle errors out. Buckets cover 10ms..10s; sustained p95 above ~1s usually indicates either a very large processlist or a slow / saturated connection to the cluster.",
            new HistogramConfiguration
            {
                Buckets = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10]
            });

        ProcessListSize = metricFactory.CreateGauge(
            "query_killer_processlist_size",
            "Number of rows returned by the most recent SHOW PROCESSLIST seen by Query Killer. " +
            "This is the total cluster-wide connection count (every connection from every user, including idle Sleep/Daemon connections and the killer's own connection) — NOT the count of kill candidates. " +
            "Use query_killer_eligible_queries for the candidate count. A persistent unbounded climb here typically points to a connection-pool leak in some upstream application.");

        EligibleQueries = metricFactory.CreateGauge(
            "query_killer_eligible_queries",
            "Number of currently active queries that match all Query Killer kill rules for this user (Command='Query' or 'Execute', Info starts with a Killer.KillableStatementPrefixes prefix, user is in Killer.UserTimeouts), or may match them as far as the first 100 bytes of Info show, but have NOT necessarily exceeded their per-user timeout yet. " +
            "Sampled once per poll. This is a leading indicator of analytical load from each configured user: a transient spike during heavy analytics windows is normal, but a sustained increase is a heads-up that timeouts and kills are likely to follow. " +
            "Label: user = SingleStore username (the key from Killer.UserTimeouts).",
            new GaugeConfiguration { LabelNames = ["user"] });

        Kills = metricFactory.CreateCounter(
            "query_killer_kills_total",
            "Number of queries Query Killer decided to terminate because they matched the kill rules AND their elapsed Time was >= the user's Killer.UserTimeouts entry. " +
            "The 'dry_run' label is 'true' when Killer.DryRun=true (the kill was logged and metered but no KILL QUERY was actually sent to the cluster) or 'false' when the kill was sent. " +
            "A non-zero rate is the primary signal that the service is actively enforcing timeouts; correlate with application-side query-timeout / connection-error spikes.",
            new CounterConfiguration { LabelNames = ["user", "dry_run"] });

        KillFailures = metricFactory.CreateCounter(
            "query_killer_kill_failures_total",
            "Number of KILL QUERY commands the Query Killer issued that the SingleStore server rejected or that failed at the network layer. " +
            "Common causes: the query already finished between SHOW PROCESSLIST and KILL (a benign race, expect a low slow background rate); insufficient privileges on the killer's DB user (it needs PROCESS to see other users' queries plus KILL/SUPER to kill them); or transient connection issues. " +
            "A persistent non-zero rate here together with a non-zero query_killer_kills_total means kills are being attempted but the cluster is not honouring them — investigate immediately. " +
            "Label: user = SingleStore username whose query the killer failed to kill.",
            new CounterConfiguration { LabelNames = ["user"] });

        KilledQueryAgeSeconds = metricFactory.CreateHistogram(
            "query_killer_killed_query_age_seconds",
            "Age in seconds of each query at the moment Query Killer decided to kill it (always >= the user's Killer.UserTimeouts value). " +
            "Useful for tuning timeouts: if observations cluster tightly just above the configured timeout the timeout is doing its job, but if observations land far above the timeout (e.g. timeout=30s but p50=120s) the poll interval Killer.PollIntervalSeconds is too coarse relative to the timeout — every excess second is wasted cluster work. " +
            "Label: user = SingleStore username whose query was killed.",
            new HistogramConfiguration
            {
                LabelNames = ["user"],
                Buckets = [1, 5, 10, 30, 60, 120, 300, 600, 1800, 3600]
            });

        DbConnectionErrors = metricFactory.CreateCounter(
            "query_killer_db_connection_errors_total",
            "Number of poll cycles in which Query Killer failed to fetch SHOW PROCESSLIST from SingleStore (this counter only covers the read path; KILL QUERY failures are tracked separately by query_killer_kill_failures_total). " +
            "Important: this metric increments on EVERY failing poll, but the corresponding error log is throttled to one line per minute to avoid log spam during sustained outages — so use this metric, not the logs, to count outage frequency or duration.");
    }
}
