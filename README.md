# Payments Ledger

A payments API built around a double-entry ledger, designed to stay correct when things fail: no duplicate charges, no lost cents, no lost events.

**Status:** early development. Payments are created, charged at a simulated gateway and posted to the ledger. Payments can be refunded in full or in part. Charges and refunds recover on their own from timeouts, gateway errors and crashes. Webhooks to merchants come next. See the [design document](docs/specs/2026-12-30-payments-ledger-design.md) for what is being built and why.

> This is a study project. It is not PCI certified and must not be used to process real payments.

## The ledger

Every movement of money is a journal: a set of debits and credits that must add up to the same amount. PostgreSQL enforces the rules below, so an application bug or a manual SQL statement cannot break them.

| Rule | How it is enforced |
|---|---|
| Debits equal credits, per currency | Constraint trigger, checked at commit |
| Posted records never change | Triggers reject `UPDATE`, `DELETE` and `TRUNCATE` on accounts, journals and entries |
| A committed journal cannot grow | Entries are only accepted in the transaction that created the journal |
| An event is never posted twice | Unique constraint on event type and source |

Amounts are integers in minor units, such as cents. The application has no floating-point money.

**Known limitation:** a database owner or superuser can disable triggers. The Compose setup uses a single role for simplicity; a production setup would run the application with a role that can only read and insert.

## Run

Requires Docker.

```sh
docker compose up --build
```

| Service | Address |
|---|---|
| API readiness | http://localhost:8080/health/ready |
| RabbitMQ management | http://localhost:15672 (`payments` / `local_only`) |

### Create a payment

Two sample merchants are created on the first run: `acme` and `globex`, both with the secret `local_only`. To choose other secrets, set `ACME_CLIENT_SECRET` and `GLOBEX_CLIENT_SECRET` before that run; existing merchants are never changed.

```sh
TOKEN=$(curl -s http://localhost:8080/connect/token \
  -d grant_type=client_credentials -d client_id=acme -d client_secret=local_only \
  -d "scope=payments:read payments:write" | sed -n 's/.*"access_token": *"\([^"]*\)".*/\1/p')

curl -i http://localhost:8080/v1/payments \
  -H "Authorization: Bearer $TOKEN" \
  -H "Idempotency-Key: order-1042" \
  -H "Content-Type: application/json" \
  -d '{"amount": 10000, "currency": "BRL", "payment_token": "tok_success", "reference": "order-1042"}'
```

Run the second command again: the response is identical and no second payment is created. Change the amount and keep the key, and the API answers `422`.

The payment starts as `pending` and is charged in the background. A moment later it is `succeeded`:

```sh
curl http://localhost:8080/v1/payments -H "Authorization: Bearer $TOKEN"
```

To refund part of it, use the payment's `id`. Send `{}` to refund everything that remains:

```sh
curl -i http://localhost:8080/v1/payments/<id>/refunds \
  -H "Authorization: Bearer $TOKEN" \
  -H "Idempotency-Key: refund-1042" \
  -H "Content-Type: application/json" \
  -d '{"amount": 3000}'
```

With the services running, `sh scripts/smoke-test.sh` checks this flow, including a gateway that never answers, a worker killed after the gateway charged and a payment created while RabbitMQ is stopped. Start the services with `FIRST_CHECK_DELAY=00:00:15` to make it faster.

The API description is at http://localhost:8080/openapi/v1.json.

Tokens last one hour. Locally they are signed with a temporary key, so they stop working when the API restarts, unless `Auth__SigningKeyPem` is set. Outside development the API requires HTTPS, a key in `Auth__SigningKeyPem` and its public address in `Auth__Issuer`. The API always requires `Gateway__WebhookSecret`.

## How idempotency works

Each request takes a PostgreSQL advisory lock on the merchant and key, then stores the payment and the response in one transaction.

| Case | Response |
|---|---|
| Same key, same request | The stored response, `202` |
| Same key, different request | `422` |
| Same key, first request still running | `409` |

The lock ends with the transaction, so a crash cannot leave a key stuck. Rejected requests are not stored, so they can be corrected and sent again with the same key. Keys expire after 24 hours.

## How a payment is processed

1. The API stores the payment and a `payment.created` event in one transaction. If RabbitMQ is down, the event waits in the database.
2. The worker publishes the event and marks it as published only after RabbitMQ confirms it.
3. The worker moves the payment to `processing`, then calls the gateway with no database transaction open.
4. One transaction stores the final status, the ledger journal, the next event and the record that the message was handled.

| Failure | Result |
|---|---|
| The same message arrives twice | The second one has no effect |
| The worker stops after the gateway approved | The message returns, and the worker asks the gateway before charging again |
| The gateway times out or answers with an error | The payment stays in `processing`, because a timeout is not a decline, and is checked later |
| PostgreSQL is down | The message is tried again until it works, waiting longer each time |
| A message cannot be read, or fails 5 times for another reason | It goes to a dead-letter queue, `payments.charge.dead` or `payments.refund.dead`, and does not block the others |

The gateway receives the payment id as an idempotency key, so submitting twice cannot charge twice.

### Recovery

A payment in `processing` is resolved by whichever comes first:

- **A scheduled check.** The worker asks the gateway after 1 minute, then waits twice as long each time, up to 1 hour. It submits the charge again only if the gateway does not know it.
- **A notification from the gateway**, sent to `POST /v1/gateway-webhooks/fake`. It must carry a valid signature less than 5 minutes old.

The worker, the check and the notification record results through the same code, which locks the payment. The first final result wins. A repeated result has no effect, and a conflicting one is logged as an error and changes nothing.

**Known limitation:** if the gateway never gives a definite answer, the payment stays in `processing`. It is never failed because of its age, and there is no manual way to resolve it.

### Refunds

A refund is processed and recovered the same way as a payment, with its own queue and the refund id as the reference.

- Creating a refund locks the payment and reserves the amount. Success turns the reserved amount into refunded, and failure releases it.
- Concurrent refunds therefore never exceed the amount paid. A check constraint in PostgreSQL enforces the same rule.
- The platform fee is not returned, so a merchant's balance may become negative.

| Request | Response |
|---|---|
| The payment did not succeed | `409` |
| The amount exceeds what remains, or nothing remains | `422` |
| The payment belongs to another merchant | `404` |

### Simulate failures

The payment token selects how the fake gateway behaves:

| Token | Behavior |
|---|---|
| `tok_success` | Approves |
| `tok_declined` | Declines |
| `tok_slow` | Approves after 3 seconds |
| `tok_timeout` | Approves, but never answers |
| `tok_error` | Fails twice without charging, then approves |
| `tok_duplicate_webhook` | Approves and sends the notification twice |

A refund behaves according to the token of its payment. The gateway keeps everything in memory, so it does not know earlier payments after a restart and declines their refunds.

With `tok_timeout` the customer was charged and the worker does not know. The payment still ends as `succeeded`, with one charge and one journal.

## Test

Requires the .NET 10 SDK. Integration tests start PostgreSQL and RabbitMQ in containers.

```sh
dotnet test
```

To run only the tests that do not need Docker:

```sh
dotnet test --filter-not-trait "Requires=Docker"
```

## Change the database

```sh
dotnet tool restore
dotnet ef migrations add <Name> -p src/PaymentsLedger.Infrastructure -s src/PaymentsLedger.Infrastructure -o Persistence/Migrations
```

`docker compose up` applies pending migrations before starting the API and the worker.

When updating the services one by one, update the worker before the API. An older worker does not know the events of a newer API and would discard them.

## Structure

| Project | Responsibility |
|---|---|
| `PaymentsLedger.Api` | HTTP endpoints |
| `PaymentsLedger.Worker` | Background processing |
| `PaymentsLedger.Domain` | Business rules, with no infrastructure dependencies |
| `PaymentsLedger.Infrastructure` | Database, messaging and gateway adapters |
| `FakeGateway` | Simulated payment gateway with controlled failures |

## License

[MIT](LICENSE)
