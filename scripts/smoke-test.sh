#!/bin/sh
# Checks the running Compose services from the outside: payments are charged once and never lost, even when
# the gateway does not answer, the worker is killed or RabbitMQ is stopped.
# Start the services with FIRST_CHECK_DELAY=00:00:15 to avoid waiting a minute for the first recovery check.
set -eu

fail() {
  echo "failed: $1" >&2
  exit 1
}

api=http://127.0.0.1:8080
run=$(date +%s)

token=$(curl -sS --fail "$api/connect/token" \
  -d grant_type=client_credentials -d client_id=acme -d "client_secret=${ACME_CLIENT_SECRET:-local_only}" \
  -d "scope=payments:read payments:write" | sed -n 's/.*"access_token": *"\([^"]*\)".*/\1/p')

[ -n "$token" ] || fail "no access token"

# Takes a unique key and a payment token. Prints the payment id, or nothing if the request failed.
create_payment() {
  curl -sS --fail "$api/v1/payments" \
    -H "Authorization: Bearer $token" -H "Idempotency-Key: $1" -H "Content-Type: application/json" \
    -d "{\"amount\": 10000, \"currency\": \"BRL\", \"payment_token\": \"$2\", \"reference\": \"$1\"}" |
    sed -n 's/.*"id": *"\([^"]*\)".*/\1/p'
}

status_of() {
  curl -sS --fail "$api/v1/payments/$1" -H "Authorization: Bearer $token" |
    sed -n 's/.*"status": *"\([^"]*\)".*/\1/p'
}

expect_succeeded() {
  [ -n "$1" ] || fail "$2 (it was not created)"
  for _ in $(seq 1 120); do
    if [ "$(status_of "$1")" = succeeded ]; then
      echo "ok: $2"
      return
    fi
    sleep 1
  done
  fail "$2 (status: $(status_of "$1"))"
}

charges_of() {
  docker compose exec -T fake-gateway wget -qO- http://127.0.0.1:8080/stats/charges |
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

expect_charged_once "$(create_payment "smoke-$run-1" tok_success)" "a payment is charged"

expect_charged_once "$(create_payment "smoke-$run-2" tok_timeout)" \
  "a payment is charged once when the gateway never answers"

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
