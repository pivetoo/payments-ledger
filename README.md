# Payments Ledger

A payments API built around a double-entry ledger, designed to stay correct when things fail: no duplicate charges, no lost cents, no lost events.

**Status:** early development. The project skeleton and health checks are in place; payments are not implemented yet. See the [design document](docs/specs/2026-12-30-payments-ledger-design.md) for what is being built and why.

> This is a study project. It is not PCI certified and must not be used to process real payments.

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
