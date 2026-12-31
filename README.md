# Payments Ledger

A payments API built around a double-entry ledger, designed to stay correct when things fail: no duplicate charges, no lost cents, no lost events.

**Status:** early development. Merchants can authenticate and create payments, and the double-entry ledger is in place. Payments stay `pending` for now: sending them to the gateway comes next. See the [design document](docs/specs/2026-12-30-payments-ledger-design.md) for what is being built and why.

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

The API description is at http://localhost:8080/openapi/v1.json.

Tokens last one hour. Locally they are signed with a temporary key, so they stop working when the API restarts. Outside development the API requires HTTPS, a key in `Auth__SigningKeyPem` and its public address in `Auth__Issuer`.

## How idempotency works

Each request takes a PostgreSQL advisory lock on the merchant and key, then stores the payment and the response in one transaction.

| Case | Response |
|---|---|
| Same key, same request | The stored response, `202` |
| Same key, different request | `422` |
| Same key, first request still running | `409` |

The lock ends with the transaction, so a crash cannot leave a key stuck. Rejected requests are not stored, so they can be corrected and sent again with the same key. Keys expire after 24 hours.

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
