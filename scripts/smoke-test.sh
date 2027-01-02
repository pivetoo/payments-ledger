#!/bin/sh
# Checks the running Compose services from the outside: payments are charged and refunded once, merchants are told
# about the results, the gateway's settlement file agrees with the ledger, and nothing is lost,
# even when the gateway does not answer, the worker is killed or RabbitMQ is stopped.
# Start the services with FIRST_CHECK_DELAY=00:00:15 to avoid waiting a minute for the first recovery check.
set -eu

fail() {
  echo "failed: $1" >&2
  exit 1
}

api=http://127.0.0.1:8080
run=$(date +%s)

# Takes a client id, its secret and the scopes.
get_token() {
  curl -sS --fail "$api/connect/token" \
    -d grant_type=client_credentials -d "client_id=$1" -d "client_secret=$2" -d "scope=$3" |
    sed -n 's/.*"access_token": *"\([^"]*\)".*/\1/p'
}

token=$(get_token acme "${ACME_CLIENT_SECRET:-local_only}" "payments:read payments:write")
admin_token=$(get_token finance "${FINANCE_CLIENT_SECRET:-local_only}" "ledger:admin")

[ -n "$token" ] && [ -n "$admin_token" ] || fail "no access token"

# Takes a unique key and a payment token. Prints the payment id, or nothing if the request failed.
create_payment() {
  curl -sS --fail "$api/v1/payments" \
    -H "Authorization: Bearer $token" -H "Idempotency-Key: $1" -H "Content-Type: application/json" \
    -d "{\"amount\": 10000, \"currency\": \"BRL\", \"payment_token\": \"$2\", \"reference\": \"$1\"}" |
    sed -n 's/.*"id": *"\([^"]*\)".*/\1/p'
}

# Takes a payment id, a unique key and an amount. Prints the refund id, or nothing if the request failed.
create_refund() {
  curl -sS --fail "$api/v1/payments/$1/refunds" \
    -H "Authorization: Bearer $token" -H "Idempotency-Key: $2" -H "Content-Type: application/json" \
    -d "{\"amount\": $3}" |
    sed -n 's/^{"id": *"\([^"]*\)".*/\1/p'
}

# Takes an id, and "refunds" if it is not a payment.
status_of() {
  curl -sS --fail "$api/v1/${2:-payments}/$1" -H "Authorization: Bearer $token" |
    sed -n 's/.*"status": *"\([^"]*\)".*/\1/p'
}

expect_succeeded() {
  [ -n "$1" ] || fail "$2 (it was not created)"
  for _ in $(seq 1 120); do
    if [ "$(status_of "$1" "${3:-payments}")" = succeeded ]; then
      echo "ok: $2"
      return
    fi
    sleep 1
  done
  fail "$2 (status: $(status_of "$1" "${3:-payments}"))"
}

# Takes a reference, and "refunds" if it is not a charge.
charges_of() {
  docker compose exec -T fake-gateway wget -qO- "http://127.0.0.1:8080/stats/${2:-charges}" |
    sed -n "s/.*\"$1\": *\([0-9]*\).*/\1/p"
}

journals_of() {
  docker compose exec -T postgres psql -U payments -d payments_ledger -Atc \
    "SELECT count(*) FROM ledger_journals WHERE source_id = '$1'"
}

expect_charged_once() {
  expect_succeeded "$1" "$2"
  [ "$(charges_of "$1")" = 1 ] || fail "$2, but the gateway made $(charges_of "$1") charges"
  [ "$(journals_of "$1")" = 1 ] || fail "$2, but the ledger has $(journals_of "$1") journals"
}

expect_refunded_once() {
  expect_succeeded "$1" "$2" refunds
  [ "$(charges_of "$1" refunds)" = 1 ] || fail "$2, but the gateway made $(charges_of "$1" refunds) refunds"
  [ "$(journals_of "$1")" = 1 ] || fail "$2, but the ledger has $(journals_of "$1") journals"
}

# Any address that answers 2xx works as a merchant here.
endpoint=$(curl -sS --fail "$api/v1/webhook-endpoints" \
  -H "Authorization: Bearer $token" -H "Content-Type: application/json" \
  -d '{"url": "http://fake-gateway:8080/health/live"}' | sed -n 's/^{"id": *"\([^"]*\)".*/\1/p')
[ -n "$endpoint" ] || fail "no webhook endpoint was registered"

# Takes how many webhooks the endpoint should have received.
expect_webhooks() {
  for _ in $(seq 1 30); do
    delivered=$(curl -sS --fail "$api/v1/webhook-deliveries?status=delivered&limit=100" \
      -H "Authorization: Bearer $token" | grep -o "\"endpoint_id\": *\"$endpoint\"" | wc -l)
    if [ "$delivered" -eq "$1" ]; then
      echo "ok: $1 webhooks are delivered"
      return
    fi
    sleep 1
  done
  fail "$1 webhooks should have been delivered, but there are $delivered"
}

charged=$(create_payment "smoke-$run-1" tok_success)
expect_charged_once "$charged" "a payment is charged"
expect_refunded_once "$(create_refund "$charged" "smoke-$run-1-refund" 3000)" "part of a payment is refunded"

unanswered=$(create_payment "smoke-$run-2" tok_timeout)
expect_charged_once "$unanswered" "a payment is charged once when the gateway never answers"
expect_refunded_once "$(create_refund "$unanswered" "smoke-$run-2-refund" 10000)" \
  "a payment is refunded once when the gateway never answers"

trap 'docker compose start worker' EXIT
killed=$(create_payment "smoke-$run-3" tok_timeout)
[ -n "$killed" ] || fail "no payment was created before killing the worker"
for _ in $(seq 1 20); do
  [ "$(charges_of "$killed")" = 1 ] && break
  sleep 0.3
done
docker compose kill worker
[ "$(charges_of "$killed")" = 1 ] || fail "the gateway should have charged before the worker was killed"
[ "$(status_of "$killed")" = processing ] || fail "the payment should still be processing"
trap - EXIT
docker compose start worker
expect_charged_once "$killed" "a payment is charged once when the worker is killed after the gateway charged"

trap 'docker compose start rabbitmq' EXIT
docker compose stop rabbitmq
waiting=$(create_payment "smoke-$run-4" tok_success)
[ -n "$waiting" ] || fail "no payment was created while RabbitMQ was stopped"
sleep 3
[ "$(status_of "$waiting")" = pending ] || fail "the payment should still be pending"
trap - EXIT
docker compose start rabbitmq
expect_charged_once "$waiting" "a payment created while RabbitMQ was stopped is charged"

# Four payments and two refunds.
expect_webhooks 6

settlement_file=$(docker compose exec -T fake-gateway wget -qO- http://127.0.0.1:8080/settlements)

# Prints the HTTP status.
import_settlement() {
  curl -sS -o /dev/null -w '%{http_code}' "$api/v1/settlements?provider=fake" \
    -H "Authorization: Bearer $admin_token" -H "Content-Type: text/csv" --data-binary "$settlement_file"
}

[ "$(import_settlement)" = 201 ] || fail "the settlement file should have been imported"
for id in "$charged" "$unanswered" "$killed" "$waiting"; do
  [ "$(journals_of "$id")" = 2 ] || fail "payment $id should have been settled once"
done
[ "$(import_settlement)" = 409 ] || fail "the same settlement file should have been rejected"
echo "ok: every payment is settled once"

journals=$(curl -sS --fail "$api/v1/ledger/journals?payment_id=$charged" -H "Authorization: Bearer $admin_token" |
  grep -o '"event_type": *"[a-z_]*"' | sed 's/.*"\([a-z_]*\)"$/\1/' | sort | tr '\n' ' ')
[ "$journals" = "payment_settled payment_succeeded refund_settled refund_succeeded " ] ||
  fail "the journals of payment $charged should show its whole history, but are: $journals"
curl -sS --fail "$api/v1/balances" -H "Authorization: Bearer $token" | grep -q '"currency": *"BRL"' ||
  fail "the merchant should have a balance"
echo "ok: the ledger shows the history of a payment"

grafana=http://127.0.0.1:3000/api/datasources/proxy/uid

# Takes a pattern and the arguments of curl. Traces and metrics take a few seconds to arrive.
expect_telemetry() {
  pattern=$1
  shift
  for _ in $(seq 1 60); do
    curl -sS "$@" | grep -q "$pattern" && return
    sleep 1
  done
  fail "Grafana should have: $pattern"
}

find_trace() {
  # Without a time range, only the last moments are searched.
  curl -sS -G "$grafana/tempo/api/search" -d "start=$run" -d "end=$(date +%s)" \
    --data-urlencode "q={ name = \"process payments.charge\" && span.payments_ledger.operation.id = \"$1\" }" |
    sed -n 's/.*"traceID": *"\([0-9a-f]*\)".*/\1/p'
}

for _ in $(seq 1 60); do
  trace=$(find_trace "$charged")
  [ -n "$trace" ] && break
  sleep 1
done
[ -n "$trace" ] || fail "payment $charged should have a trace"
for service in payments-ledger-api payments-ledger-worker fake-gateway; do
  expect_telemetry "\"$service\"" "$grafana/tempo/api/traces/$trace"
done
echo "ok: one trace follows the payment through the API, the worker and the gateway"

expect_telemetry '"value":\[[0-9.]*,"0"\]' -G "$grafana/prometheus/api/v1/query" \
  --data-urlencode "query=max(payments_ledger_ledger_unbalanced_journals)"
expect_telemetry '"status":"succeeded"' -G "$grafana/prometheus/api/v1/query" \
  --data-urlencode "query=payments_ledger_operations_finished_total > 0"
echo "ok: the metrics arrive and every journal balances"
