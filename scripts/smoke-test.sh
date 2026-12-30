#!/usr/bin/env bash
# Runs a query-killer image the way production does (/bin/sh entrypoint shim, shell health check, 0.25 CPU and
# 512 MB) next to a real database, and checks that it kills what it should and stops cleanly.
#
#   scripts/smoke-test.sh <image>
#
# The database is the one docker-compose.yml names: SingleStore on x86-64, MariaDB elsewhere (the SingleStore dev
# image is amd64 only). DB_SERVICE=singlestore|mariadb overrides that. It cleans up after itself and publishes only
# a random port on 127.0.0.1, so it runs next to anything else.
set -euo pipefail

image=${1:?usage: $0 <image>}
root=$(cd "$(dirname "$0")/.." && pwd)
name=${SMOKE_NAME:-query-killer-smoke-$$}

case "$(uname -m)" in
  x86_64) db_service=${DB_SERVICE:-singlestore} ;;
  *) db_service=${DB_SERVICE:-mariadb} ;;
esac
db_image=$(docker compose -f "$root/docker-compose.yml" --profile '*' config --images "$db_service")

# MariaDB split the right to kill others' queries off from SUPER.
case "$db_service" in
  singlestore) db_client=singlestore killer_grants='PROCESS, SUPER' ;;
  mariadb) db_client=mariadb killer_grants='PROCESS, SUPER, CONNECTION ADMIN' ;;
  *) echo "Unknown DB_SERVICE $db_service" >&2; exit 2 ;;
esac

log() { printf '%s %s\n' "$(date +%T)" "$*"; }
fail() {
  log "FAILED: $*"
  docker logs --tail 50 "$name-killer" || true
  exit 1
}
cleanup() {
  docker rm -f "$name-killer" "$name-db" >/dev/null 2>&1 || true
  docker network rm "$name" >/dev/null 2>&1 || true
}
trap cleanup EXIT

# wait_for <seconds> <command...>
wait_for() {
  local deadline=$((SECONDS + $1))
  shift
  until "$@" >/dev/null 2>&1; do
    ((SECONDS < deadline)) || return 1
    sleep 1
  done
}

# sql <user> <password> <statement>
sql() { docker exec "$name-db" "$db_client" -h127.0.0.1 -u"$1" -p"$2" -N -e "$3"; }

log "Starting $db_image"
docker network create "$name" >/dev/null
docker run -d --name "$name-db" --network "$name" \
  -e ROOT_PASSWORD=root -e MARIADB_ROOT_PASSWORD=root "$db_image" >/dev/null
wait_for 180 sql root root 'SELECT 1' || { docker logs --tail 50 "$name-db"; fail 'the database did not start'; }
sql root root "
  CREATE USER 'SmokeKiller'@'%' IDENTIFIED BY 'killer-pw';
  GRANT $killer_grants ON *.* TO 'SmokeKiller'@'%';
  CREATE USER 'SmokeListed'@'%' IDENTIFIED BY 'listed-pw';
  CREATE USER 'SmokeUnlisted'@'%' IDENTIFIED BY 'unlisted-pw';"

# The entrypoint shim of the production deployment, word for word.
# shellcheck disable=SC2016
shim='set -e
if [ -n "${SINGLESTORE_TLS_CA:-}" ]; then
  printf '\''%s\n'\'' "$SINGLESTORE_TLS_CA" > /tmp/singlestore-ca.pem
  export SSL_CERT_FILE=/tmp/singlestore-ca.pem SSL_CERT_DIR=/nonexistent
fi
if [ -n "${KILLER_USER_TIMEOUTS:-}" ]; then
  IFS='\'','\''
  for pair in $KILLER_USER_TIMEOUTS; do
    user=${pair%%=*}
    timeout=${pair#*=}
    if [ -n "$user" ] && [ -n "$timeout" ]; then
      export "Killer__UserTimeouts__${user}=${timeout}"
    fi
  done
  unset IFS
fi
exec dotnet QueryKiller.AspNetCore.dll
'

log "Starting $image"
docker run -d --name "$name-killer" --network "$name" -p 127.0.0.1::9092 \
  --cpus 0.25 --memory 512m \
  -e ASPNETCORE_URLS=http://+:9092 \
  -e SingleStore__Host="$name-db" \
  -e SingleStore__Port=3306 \
  -e SingleStore__SslMode=Preferred \
  -e SingleStore__ConnectTimeoutSeconds=10 \
  -e SingleStore__CommandTimeoutSeconds=10 \
  -e SingleStore__User=SmokeKiller \
  -e SingleStore__Password=killer-pw \
  -e Killer__PollIntervalSeconds=2 \
  -e Killer__DryRun=false \
  -e KILLER_USER_TIMEOUTS='SmokeListed=3,smokeunlisted=3' \
  --health-cmd "grep -qE ' 0+:2384 0+:0+ 0A ' /proc/net/tcp /proc/net/tcp6" \
  --health-interval 2s --health-timeout 5s --health-retries 30 \
  --entrypoint /bin/sh "$image" -c "$shim" >/dev/null

health() { [ "$(docker inspect -f '{{.State.Health.Status}}' "$name-killer")" = healthy ]; }
wait_for 60 health || fail 'the health check never passed'
url="http://$(docker port "$name-killer" 9092/tcp | head -1)"
[ "$(curl -fsS "$url/")" = ok ] || fail 'GET / did not answer ok'
metrics() { curl -fsS "$url/metrics"; }
metric() { metrics | grep -F "$1" >/dev/null; }
polling() { metrics | grep -E '^query_killer_polls_total\{result="success"\} [1-9]' >/dev/null; }
wait_for 30 polling || fail 'no successful poll'

log 'Running a long query as a listed and as an unlisted user'
started=$SECONDS
sql SmokeUnlisted unlisted-pw 'SELECT SLEEP(15)' >/dev/null &
unlisted=$!
sql SmokeListed listed-pw 'SELECT SLEEP(60)' >/dev/null 2>&1 || true
took=$((SECONDS - started))
((took >= 3 && took < 15)) || fail "the listed user's query took ${took}s, expected it killed after 3 to 15"
log "The listed user's query was killed after ${took}s"
wait "$unlisted" || fail "the unlisted user's query failed"
((SECONDS - started >= 15)) || fail "the unlisted user's query was cut short"

metric 'query_killer_kills_total{user="SmokeListed",dry_run="false"} 1' || fail 'the kill is not in the metrics'
metric 'query_killer_db_connection_errors_total 0' || fail 'there were database errors'
docker logs "$name-killer" 2>&1 | grep '"LogLevel":"Warning"' | grep '"Message":"Killed query Id=[0-9]* User=SmokeListed ' >/dev/null \
  || fail 'the kill is not in the log'
if docker logs "$name-killer" 2>&1 | grep -E '"LogLevel":"(Error|Critical)"'; then fail 'errors in the log'; fi

log 'Stopping it'
docker stop -t 20 "$name-killer" >/dev/null
exit_code=$(docker inspect -f '{{.State.ExitCode}}' "$name-killer")
[ "$exit_code" = 0 ] || fail "exit code $exit_code after SIGTERM"
docker logs "$name-killer" 2>&1 | grep 'query-killer hosted service loop has stopped' >/dev/null || fail 'the loop did not stop cleanly'
log 'Passed'
