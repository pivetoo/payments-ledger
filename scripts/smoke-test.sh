#!/bin/sh
# Checks the running Compose services from the outside: a payment is charged, and none is lost
# while RabbitMQ is stopped.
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

# Prints the payment id. A failed request prints nothing.
create_payment() {
  curl -sS --fail "$api/v1/payments" \
    -H "Authorization: Bearer $token" -H "Idempotency-Key: $1" -H "Content-Type: application/json" \
    -d "{\"amount\": 10000, \"currency\": \"BRL\", \"payment_token\": \"tok_success\", \"reference\": \"$1\"}" |
    sed -n 's/.*"id": *"\([^"]*\)".*/\1/p'
}

status_of() {
  curl -sS --fail "$api/v1/payments/$1" -H "Authorization: Bearer $token" |
    sed -n 's/.*"status": *"\([^"]*\)".*/\1/p'
}

expect_succeeded() {
  [ -n "$1" ] || fail "$2 (it was not created)"
  for _ in $(seq 1 60); do
    if [ "$(status_of "$1")" = succeeded ]; then
      echo "ok: $2"
      return
    fi
    sleep 1
  done
  fail "$2 (status: $(status_of "$1"))"
}

expect_succeeded "$(create_payment "smoke-$run-1")" "a payment is charged"

trap 'docker compose start rabbitmq' EXIT
docker compose stop rabbitmq
waiting=$(create_payment "smoke-$run-2")
[ -n "$waiting" ] || fail "no payment was created while RabbitMQ was stopped"
sleep 3
[ "$(status_of "$waiting")" = pending ] || fail "the payment should still be pending"
trap - EXIT
docker compose start rabbitmq
expect_succeeded "$waiting" "a payment created while RabbitMQ was stopped is charged"
