#!/usr/bin/env bash
# Runs a query-killer image the way production does (/bin/sh entrypoint shim, shell health check, 0.25 CPU and
# 512 MB) next to a real database, and checks that it kills what it should and stops cleanly. With SingleStore it also
# does so over TLS, trusting only the CA it's given (SslMode=VerifyCA), and checks that another CA is refused.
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
tls=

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
  [ -z "$tls" ] || rm -rf "$tls"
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

# start_killer <ssl mode> <PEM of the CA to trust, or nothing>: starts the image, up to a passing health check
start_killer() {
  docker rm -f "$name-killer" >/dev/null 2>&1 || true
  docker run -d --name "$name-killer" --network "$name" -p 127.0.0.1::9092 \
    --cpus 0.25 --memory 512m \
    -e ASPNETCORE_URLS=http://+:9092 \
    -e SingleStore__Host="$name-db" \
    -e SingleStore__Port=3306 \
    -e SingleStore__SslMode="$1" \
    -e SingleStore__ConnectTimeoutSeconds=10 \
    -e SingleStore__CommandTimeoutSeconds=10 \
    -e SingleStore__User=SmokeKiller \
    -e SingleStore__Password=killer-pw \
    -e SINGLESTORE_TLS_CA="$2" \
    -e Killer__PollIntervalSeconds=2 \
    -e Killer__DryRun=false \
    -e KILLER_USER_TIMEOUTS='SmokeListed=3,smokeunlisted=3' \
    --health-cmd "grep -qE ' 0+:2384 0+:0+ 0A ' /proc/net/tcp /proc/net/tcp6" \
    --health-interval 2s --health-timeout 5s --health-retries 30 \
    --entrypoint /bin/sh "$image" -c "$shim" >/dev/null
  wait_for 60 health || fail 'the health check never passed'
  url="http://$(docker port "$name-killer" 9092/tcp | head -1)"
}
health() { [ "$(docker inspect -f '{{.State.Health.Status}}' "$name-killer")" = healthy ]; }
metrics() { curl -fsS "$url/metrics"; }
metric() { metrics | grep -F "$1" >/dev/null; }
# polled <success|error>
polled() { metrics | grep -E "^query_killer_polls_total\{result=\"$1\"\} [1-9]" >/dev/null; }

# check_kill: a listed user's query is killed in time, and that shows
check_kill() {
  local started=$SECONDS took
  sql SmokeListed listed-pw 'SELECT SLEEP(60)' >/dev/null 2>&1 || true
  took=$((SECONDS - started))
  ((took >= 3 && took < 15)) || fail "the listed user's query took ${took}s, expected it killed after 3 to 15"
  log "The listed user's query was killed after ${took}s"
  wait_for 5 metric 'query_killer_kills_total{user="SmokeListed",dry_run="false"} 1' || fail 'the kill is not in the metrics'
  metric 'query_killer_db_connection_errors_total 0' || fail 'there were database errors'
  docker logs "$name-killer" 2>&1 | grep '"LogLevel":"Warning"' | grep '"Message":"Killed query Id=[0-9]* User=SmokeListed ' >/dev/null \
    || fail 'the kill is not in the log'
  if docker logs "$name-killer" 2>&1 | grep -E '"LogLevel":"(Error|Critical)"'; then fail 'errors in the log'; fi
}

# check_stop: SIGTERM ends it cleanly
check_stop() {
  local exit_code
  docker stop -t 20 "$name-killer" >/dev/null
  exit_code=$(docker inspect -f '{{.State.ExitCode}}' "$name-killer")
  [ "$exit_code" = 0 ] || fail "exit code $exit_code after SIGTERM"
  docker logs "$name-killer" 2>&1 | grep 'query-killer hosted service loop has stopped' >/dev/null || fail 'the loop did not stop cleanly'
}

log "Starting $image"
start_killer Preferred ''
[ "$(curl -fsS "$url/")" = ok ] || fail 'GET / did not answer ok'
wait_for 30 polled success || fail 'no successful poll'

log 'Running a long query as a listed and as an unlisted user'
started=$SECONDS
sql SmokeUnlisted unlisted-pw 'SELECT SLEEP(15)' >/dev/null &
unlisted=$!
check_kill
wait "$unlisted" || fail "the unlisted user's query failed"
((SECONDS - started >= 15)) || fail "the unlisted user's query was cut short"
check_stop
log 'Stopped cleanly'

if [ "$db_service" != singlestore ]; then
  # MariaDB proves its certificate with the user's password too, and the connector then accepts any CA.
  log "SKIPPED: the TLS part, which needs SingleStore instead of $db_service"
  log 'Passed'
  exit 0
fi

log 'Turning on TLS in the database'
tls=$(mktemp -d)
for ca in right wrong; do
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=$ca smoke CA" -addext basicConstraints=critical,CA:TRUE \
    -keyout "$tls/$ca-ca.key" -out "$tls/$ca-ca.pem" 2>/dev/null
done
openssl req -newkey rsa:2048 -nodes -subj /CN=smoke -keyout "$tls/server.key" -out "$tls/server.csr" 2>/dev/null
openssl x509 -req -days 2 -in "$tls/server.csr" -CA "$tls/right-ca.pem" -CAkey "$tls/right-ca.key" -CAcreateserial \
  -out "$tls/server.pem" 2>/dev/null
docker cp -q "$tls" "$name-db:/tls"
docker exec -u 0 "$name-db" chmod -R a+rX /tls
for setting in ssl_ca=right-ca.pem ssl_cert=server.pem ssl_key=server.key; do
  docker exec "$name-db" sdb-admin update-config --all --key "${setting%%=*}" --value "/tls/${setting#*=}" -y >/dev/null
done
docker restart "$name-db" >/dev/null
wait_for 180 sql root root 'SELECT 1' || fail 'the database did not start with TLS'
sql root root "GRANT $killer_grants ON *.* TO 'SmokeKiller'@'%' REQUIRE SSL"

log 'Connecting with SslMode=VerifyCA and the right CA'
start_killer VerifyCA "$(cat "$tls/right-ca.pem")"
wait_for 30 polled success || fail 'no successful poll over TLS'
check_kill
check_stop

log 'Connecting with SslMode=VerifyCA and another CA'
start_killer VerifyCA "$(cat "$tls/wrong-ca.pem")"
wait_for 30 polled error || fail 'no failed poll with the wrong CA'
if polled success; then fail 'it connected to a server with a certificate from another CA'; fi
docker logs "$name-killer" 2>&1 | grep 'RemoteCertificateChainErrors' >/dev/null || fail 'it was not refused for its certificate'
check_stop
log 'Refused'

log 'Passed'
