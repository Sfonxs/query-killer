using Prometheus;

public sealed class QueryKillerMetrics
{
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
        Polls = metricFactory.CreateCounter(
            "query_killer_polls_total",
            "Total number of processlist polls.",
            new CounterConfiguration { LabelNames = ["result"] });

        PollDurationSeconds = metricFactory.CreateHistogram(
            "query_killer_poll_duration_seconds",
            "Duration of each processlist poll round-trip.",
            new HistogramConfiguration
            {
                Buckets = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10]
            });

        ProcessListSize = metricFactory.CreateGauge(
            "query_killer_processlist_size",
            "Number of rows returned by the last SHOW PROCESSLIST.");

        EligibleQueries = metricFactory.CreateGauge(
            "query_killer_eligible_queries",
            "Number of currently active queries (matching kill rules) per configured user, regardless of timeout.",
            new GaugeConfiguration { LabelNames = ["user"] });

        Kills = metricFactory.CreateCounter(
            "query_killer_kills_total",
            "Total number of queries killed (or that would have been killed in DryRun mode).",
            new CounterConfiguration { LabelNames = ["user", "dry_run"] });

        KillFailures = metricFactory.CreateCounter(
            "query_killer_kill_failures_total",
            "Total number of KILL QUERY commands that errored.",
            new CounterConfiguration { LabelNames = ["user"] });

        KilledQueryAgeSeconds = metricFactory.CreateHistogram(
            "query_killer_killed_query_age_seconds",
            "Age in seconds of queries at the moment they were killed.",
            new HistogramConfiguration
            {
                LabelNames = ["user"],
                Buckets = [1, 5, 10, 30, 60, 120, 300, 600, 1800, 3600]
            });

        DbConnectionErrors = metricFactory.CreateCounter(
            "query_killer_db_connection_errors_total",
            "Total number of database connection / query errors.");
    }
}
