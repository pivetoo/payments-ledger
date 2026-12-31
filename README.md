# Payments Ledger

A payments API built around a double-entry ledger, designed to stay correct when things fail: no duplicate charges, no lost cents, no lost events.

**Status:** early development. The double-entry ledger is in place; payments are not implemented yet. See the [design document](docs/specs/2026-12-30-payments-ledger-design.md) for what is being built and why.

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
