# Query Killer

A self-hosted "kill switch" for SingleStore that simulates per-user query timeouts. It periodically polls `SHOW PROCESSLIST` and issues `KILL QUERY <id>` for `SELECT` queries from configured users that have exceeded their per-user timeout.

## Why?

Query timeouts (`max_execution_time`, per-user resource limits, etc.) are not available on the **free** or **self-managed** editions of SingleStore. A runaway analytics query from a single application can saturate the cluster and impact every other workload sharing it.

This service fills that gap. Configure it once with a map of `username -> timeout (seconds)`, point it at your cluster, and it will keep an eye on long-running `SELECT` queries from those users and kill the ones that overstay their welcome.

## How It Works

1. Every `PollIntervalSeconds` (default `5s`) the service runs `SHOW PROCESSLIST` against your cluster.
2. For each row, it decides whether the query should be killed using these rules:
   - The row's connection is not our own (we never kill ourselves).
   - The `User` is present in `Killer.UserTimeouts`.
   - The `Command` is `Query`, or `Execute` for a statement prepared on the server (so `Sleep`, `Daemon`, `Connect`, etc. are ignored).
   - The `Info` (the actual SQL) starts with one of `Killer.KillableStatementPrefixes` (default `SELECT` and `WITH`), after any comments and opening brackets. `INSERT`, `UPDATE`, `UPSERT`, `DELETE`, `SHOW`, … are never killed by default. A `WITH` query is only killed when a `SELECT` follows its common table expressions, never a `WITH … INSERT`, `UPDATE`, `DELETE` or `REPLACE`.
   - The `Time` (seconds since the query started) is `>=` the user's configured timeout.

   `SHOW PROCESSLIST` cuts the `Info` at 100 bytes. When that doesn't show what a query over its timeout is, the service looks at up to 100,000 characters of it in `information_schema.PROCESSLIST` (SingleStore ends that text at the first emoji). If that doesn't show it either, the query is left alone.
3. Each match is killed with `KILL QUERY <id>`, which terminates the running statement but leaves the client's connection alive so the application sees a clean error instead of being disconnected.
4. Every poll, every kill, and every error is logged structurally and exported as Prometheus metrics on `/metrics`.

## Installation & Setup

### Prerequisites

- Docker & Docker Compose (or any container runtime)
- A reachable SingleStore cluster (MariaDB works too, MySQL 8.4 doesn't: the connector can't log in to it)

### Running Locally

1. Clone the repository:
   ```sh
   git clone https://github.com/Sfonxs/query-killer.git
   cd query-killer
   ```
2. Edit [docker-compose.yml](./docker-compose.yml) — at minimum set `SingleStore__User`, `SingleStore__Password`, `SingleStore__Host`, and your `Killer__UserTimeouts__*` entries.
3. Build and run:
   ```sh
   docker-compose up -d --build
   ```
4. Metrics are exposed at `http://localhost:9092/metrics`.

> The bundled `singlestore` service uses the official `ghcr.io/singlestore-labs/singlestoredb-dev` dev image, which runs in trial mode out of the box (no license key required). The `platform: linux/amd64` pin keeps it portable to Apple Silicon hosts. If you already have a SingleStore cluster, simply remove the `singlestore` service from compose and point `SingleStore__Host` at your cluster.

### Running in Production

Pin a published version (see [Releasing](#releasing)), preferably with its digest, and supply secrets via your orchestrator:

```yaml
services:
  query-killer:
    image: ghcr.io/sfonxs/query-killer:2.0.0
    restart: always
    environment:
      - SingleStore__Host=db.internal
      - SingleStore__Port=3306
      - SingleStore__User=query_killer
      - SingleStore__Password=${QK_PASSWORD}
      - SingleStore__SslMode=Required
      - Killer__PollIntervalSeconds=5
      - Killer__DryRun=false
      - Killer__UserTimeouts__IntegrationsProduction=60
      - Killer__UserTimeouts__CoreProduction=30
    ports:
      - '9092:8080'
```

The DB user the killer connects with needs the standard `PROCESS` privilege (to see other users' queries via `SHOW PROCESSLIST`) and `SUPER` (or appropriate `KILL` privilege) to kill them.

## Configuration

The service can be configured via [`appsettings.json`](./QueryKiller.AspNetCore/appsettings.json) or environment variables. Use `__` (double underscore) instead of `:` when configuring via env vars (this is the standard ASP.NET Core convention).

### `SingleStore` section

| Setting                              | Description                                                                                              | Default       |
|--------------------------------------|----------------------------------------------------------------------------------------------------------|---------------|
| `SingleStore.Host`                   | Hostname or IP of the SingleStore cluster.                                                               | `localhost`   |
| `SingleStore.Port`                   | TCP port.                                                                                                | `3306`        |
| `SingleStore.User`                   | Username with `PROCESS` and `KILL` privileges.                                                           | `root`        |
| `SingleStore.Password`               | Password for the user.                                                                                   | ``            |
| `SingleStore.Database`               | Default database. Optional — only needed if your auth setup requires a default DB.                      | ``            |
| `SingleStore.SslMode`                | `None`, `Preferred`, `Required`, `VerifyCA`, or `VerifyFull`.                                            | `Preferred`   |
| `SingleStore.ConnectTimeoutSeconds`  | Connection timeout.                                                                                      | `10`          |
| `SingleStore.CommandTimeoutSeconds`  | Per-command timeout.                                                                                     | `10`          |
| `SingleStore.AllowPublicKeyRetrieval`| Allow the connector to fetch the server's RSA public key over an unencrypted connection (for `caching_sha2_password`). Only relevant when `SslMode=None`. | `false`       |

### `Killer` section

| Setting                              | Description                                                                                                                        | Default                |
|--------------------------------------|------------------------------------------------------------------------------------------------------------------------------------|------------------------|
| `Killer.PollIntervalSeconds`         | How often to run `SHOW PROCESSLIST`.                                                                                               | `5`                    |
| `Killer.DryRun`                      | When `true`, the service logs and emits the kill metric (with `dry_run="true"`) but does **not** issue `KILL QUERY`. Use this for safe rollout. | `false`                |
| `Killer.KillableStatementPrefixes`   | Whitelist of leading SQL keywords that mark a statement as eligible for killing. Comments, whitespace and opening brackets at the start of `Info` are stripped before matching. `WITH` only covers `WITH … SELECT`. | `["SELECT", "WITH"]` |
| `Killer.UserTimeouts`                | Map of SingleStore username → timeout in seconds. Users not present in this map are **never** touched.                              | `{}`                   |

#### Configuring `UserTimeouts` via environment variables

```sh
- Killer__UserTimeouts__IntegrationsProduction=60
- Killer__UserTimeouts__CoreProduction=30
- Killer__UserTimeouts__SomeAnalyticsUser=300
```

#### Customizing `KillableStatementPrefixes` via env vars

```sh
- Killer__KillableStatementPrefixes__0=SELECT
- Killer__KillableStatementPrefixes__1=WITH
```

## API Endpoints

| Endpoint   | Method | Description                                       |
|------------|--------|---------------------------------------------------|
| `/`        | `GET`  | Health check (returns `ok`).                      |
| `/metrics` | `GET`  | Exposes Prometheus metrics for scraping.          |

## Metrics

All metrics are namespaced `query_killer_*` and are the only metrics exposed by the service (no default .NET runtime collectors are registered, keeping the surface clean).

| Metric                                       | Type      | Labels                | Description                                                                                                  |
|----------------------------------------------|-----------|-----------------------|--------------------------------------------------------------------------------------------------------------|
| `query_killer_polls_total`                   | Counter   | `result`              | Total number of `SHOW PROCESSLIST` polls; `result` is `success` or `error`.                                  |
| `query_killer_poll_duration_seconds`         | Histogram | —                     | Duration of each poll round-trip.                                                                            |
| `query_killer_processlist_size`              | Gauge     | —                     | Rows returned by the most recent `SHOW PROCESSLIST`.                                                         |
| `query_killer_eligible_queries`              | Gauge     | `user`                | Currently running queries (matching kill rules) per configured user, regardless of whether they timed out.   |
| `query_killer_kills_total`                   | Counter   | `user`, `dry_run`     | Number of queries killed (or that would be killed in `DryRun`).                                              |
| `query_killer_kill_failures_total`           | Counter   | `user`                | Number of `KILL QUERY` calls that errored.                                                                   |
| `query_killer_killed_query_age_seconds`      | Histogram | `user`                | Age (in seconds) of queries at the moment they were killed.                                                  |
| `query_killer_db_connection_errors_total`    | Counter   | —                     | Database connection / query errors during a poll.                                                            |

## Sample Log Output

The service uses the built-in .NET `Json` console formatter so each log event is a single line of structured JSON. This plays nicely with container log drivers (one CloudWatch event per log entry, no orphaned indented "message" lines) and lets log aggregators query fields directly:

```json
{"Timestamp":"2026-05-12T18:00:01.123Z ","EventId":0,"LogLevel":"Warning","Category":"QueryKillerService","Message":"Killed query Id=53457684 User=IntegrationsProduction Time=144s Db=integrations_production_main Host=10.0.3.162:51983 Info=\"SELECT * FROM big_table WHERE ...\"","State":{...}}
{"Timestamp":"2026-05-12T18:00:06.456Z ","EventId":0,"LogLevel":"Warning","Category":"QueryKillerService","Message":"[DryRun] Would kill query Id=53457690 User=CoreProduction Time=42s Db=core_production_main Host=10.0.2.171:11696 Info=\"SELECT count(*) FROM ...\"","State":{...}}
```

If you'd rather have the classic human-readable two-line format locally (e.g. for `docker compose logs -f`), override the formatter via env var:

```sh
- Logging__Console__FormatterName=simple
```

### CloudWatch tips

With JSON logging, prefer field-based metric filters over token matching — they're reliable and case-safe:

```
{ $.LogLevel = "Error" || $.LogLevel = "Critical" }
```

And in CloudWatch Logs Insights:

```
fields @timestamp, LogLevel, Category, Message, Exception
| filter LogLevel in ["Error", "Critical"]
| sort @timestamp desc
```

## Versions

.NET 10 (LTS), on the `mcr.microsoft.com/dotnet/aspnet:10.0-noble` image. [`global.json`](./global.json) sets the SDK. Dependabot proposes updates every week, base images included.

## Notes on the SingleStore connector

The service uses [`SingleStoreConnector`](https://www.nuget.org/packages/SingleStoreConnector) — the official async ADO.NET provider for SingleStore (a SingleStore-maintained fork of `MySqlConnector`, MIT-licensed). All DB-touching code is isolated in [`QueryKiller.AspNetCore/src/SingleStoreClient.cs`](./QueryKiller.AspNetCore/src/SingleStoreClient.cs).

## Testing

You need the .NET 10 SDK and Docker. The integration tests reuse the `singlestore` service from this repo's [`docker-compose.yml`](./docker-compose.yml) — the SingleStore dev image is heavy, so we never tear it down between runs.

```sh
docker compose up -d singlestore   # one-time, then leave it running
dotnet test
```

If a container named `singlestore` is already running, the test fixture connects to its mapped port automatically. If not, it shells out to `docker compose up -d singlestore` for you on first run.

Override the endpoint via env vars when needed:

```sh
SINGLESTORE_TEST_HOST=localhost \
SINGLESTORE_TEST_PORT=25602 \
SINGLESTORE_TEST_USER=root \
SINGLESTORE_TEST_PASS=root \
dotnet test
```

The suite contains:

- **Unit tests** for `SqlStatementClassifier` (which statements are killable reads) and `QueryKillerService` (decision rules, dry-run, kill failures, throttled error logging, metrics) using a fake `ISingleStoreClient`.
- **Outage tests** that put a proxy between the killer and the database: a lost connection, or a server that hangs (after the TLS handshake too), is a failed poll that is metered, logged at most once a minute and recovered from, and never holds up a shutdown.
- **Integration tests** that exercise the full pipeline end-to-end against a real SingleStore: long-running reads from a configured user are killed, its writes complete, an unconfigured user's query is left alone, and `DryRun` is verified to log+meter without issuing the kill.

No SingleStore license key is required — the dev container runs in trial mode automatically.

The SingleStore dev image is amd64 only. On ARM64 the suite also passes against MariaDB:

```sh
docker compose up -d mariadb
SINGLESTORE_TEST_HOST=127.0.0.1 SINGLESTORE_TEST_PORT=3306 dotnet test
```

The smoke test runs a built image the way production does, next to a real database: it checks that a long query is killed, that an unlisted user's isn't, and that the container stops cleanly. Against SingleStore it repeats the kill over TLS with `SslMode=VerifyCA`, and checks that a server with a certificate from another CA is refused:

```sh
docker build -t query-killer:test .
scripts/smoke-test.sh query-killer:test
```

The **Tests** workflow runs all of this on amd64 and ARM64, for every pull request and push to `master`.

## Releasing

Run the **Build and Publish Docker Image** workflow with a version, `X.Y.Z` or `X.Y.Z-rc.N`. It publishes `ghcr.io/sfonxs/query-killer:<version>` for linux/amd64 and linux/arm64 and shows its digest in the job summary. A published version is never overwritten. `latest` only moves for a version without `-rc`, run from `master`.

## Contributing

Contributions are welcome! Feel free to open issues or pull requests.

## Contact

For any inquiries, reach out via [GitHub Issues](https://github.com/Sfonxs/query-killer/issues).
