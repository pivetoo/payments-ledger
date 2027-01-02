# Payments Ledger

A payments API built around a double-entry ledger, designed to stay correct when things fail: no duplicate charges, no lost cents, no lost events.

**Status:** early development. Payments are created, charged at a simulated gateway and posted to the ledger. Payments can be refunded in full or in part. Charges and refunds recover on their own from timeouts, gateway errors and crashes. Merchants are told about results through signed webhooks. The gateway's settlement files are imported and compared with the ledger. Traces and metrics are collected with OpenTelemetry and shown in Grafana. Load tests come next. See the [design document](docs/specs/2026-12-30-payments-ledger-design.md) for what is being built and why.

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

Two sample merchants are created on the first run: `acme` and `globex`, both with the secret `local_only`. To choose other secrets, set `ACME_CLIENT_SECRET` and `GLOBEX_CLIENT_SECRET` before that run; existing merchants are never changed. An admin client, `finance`, is created the same way, with its secret in `FINANCE_CLIENT_SECRET`.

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

To be told when payments and refunds finish, register an address before creating them. Any address that answers `2xx` works for a first look, such as the health check of the fake gateway:

```sh
curl -i http://localhost:8080/v1/webhook-endpoints \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"url": "http://fake-gateway:8080/health/live"}'

curl http://localhost:8080/v1/webhook-deliveries -H "Authorization: Bearer $TOKEN"
```

To compare the ledger with the gateway, see [Settlement and reconciliation](#settlement-and-reconciliation).

With the services running, `sh scripts/smoke-test.sh` checks this flow, including a gateway that never answers, a worker killed after the gateway charged and a payment created while RabbitMQ is stopped. Start the services with `FIRST_CHECK_DELAY=00:00:15` to make it faster.

The API description is at http://localhost:8080/openapi/v1.json.

Tokens last one hour. Locally they are signed with a temporary key, so they stop working when the API restarts, unless `Auth__SigningKeyPem` is set. Outside development the API requires HTTPS, a key in `Auth__SigningKeyPem` and its public address in `Auth__Issuer`. The API always requires `Gateway__WebhookSecret`, and the API and the worker require the same `Webhooks__EncryptionKey`: 32 random bytes in base64, for example from `openssl rand -base64 32`. There is no key rotation, so changing it makes the secrets of existing webhook endpoints unreadable.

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
| A message cannot be read, or fails 5 times for another reason | It goes to a dead-letter queue, `payments.charge.dead`, `payments.refund.dead` or `payments.webhook.dead`, and does not block the others |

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

## Webhooks

`POST /v1/webhook-endpoints` registers an address and returns its secret. The secret is shown only once and is stored encrypted. From then on, every active endpoint of the merchant receives `payment.succeeded`, `payment.failed`, `refund.succeeded` and `refund.failed`:

```json
{
  "id": "0199f3a2-7c11-7e90-b1d4-2f6a9c0e5b77",
  "type": "payment.succeeded",
  "created_at": "2027-01-01T12:00:00+00:00",
  "data": {
    "id": "0199f3a2-5a20-7b03-9c1e-0d4b8f6a2e19",
    "status": "succeeded",
    "amount": 10000,
    "currency": "BRL",
    "reference": "order-1042"
  }
}
```

The `data` of a refund has a `payment_id` instead of a `reference`.

### Verify the signature

Every request has a header such as `Webhook-Signature: t=1798804800,v1=5f8a...`. The value of `v1` is the HMAC-SHA256, in lowercase hexadecimal, of `t`, a dot and the body. The key is the whole secret, including `whsec_`.

```csharp
static bool IsAuthentic(string header, byte[] body, string secret)
{
    if (header.Split(',') is not [['t', '=', .. var time], ['v', '1', '=', .. var signature]]
        || !long.TryParse(time, out var seconds)
        || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > 300)
    {
        return false;
    }

    byte[] signed = [.. Encoding.UTF8.GetBytes($"{time}."), .. body];
    var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed));

    return CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature));
}
```

- Use the bytes as they arrived. Parsing the JSON and writing it again changes them.
- Reject old timestamps, so that a captured request cannot be sent again later. Each attempt is signed again, so a retry is never too old.

### Ignore repeated events

An event may arrive more than once, for example when your answer is lost on the way, and events may arrive in any order. The `id` is the same in every attempt and for every endpoint. Store it with a unique constraint in the same transaction as your own change, and answer `2xx` if it is already there:

```sql
INSERT INTO received_events (id) VALUES (@id) ON CONFLICT DO NOTHING;
-- No row inserted: the event was already handled.
```

### Retries

- Any `2xx` within 10 seconds is a success. Everything else is tried again, including redirects, which are not followed.
- There are 8 attempts over about 24 hours, after 1 min, 5 min, 30 min, 2 h, 4 h, 7 h and 10 h, each with up to 10% more at random. Then the delivery is `failed`.
- `GET /v1/webhook-deliveries` lists the deliveries, filtered by `status`. An empty `last_response_code` means that there was no answer.
- `POST /v1/webhook-deliveries/{id}/retry` makes one more attempt. It answers `409` while the delivery is still `pending`.
- If the worker stops while sending, the delivery is sent again a minute later.
- Each worker sends at most 10 deliveries of a merchant at the same time, so a merchant that answers slowly does not hold up the others.

### Where webhooks can go

A merchant chooses the address, so it must not become a way into the internal network. Outside development only `https` is accepted. The worker checks the IP address at the moment it connects, after resolving the name, and refuses private, local and reserved ones. Checking only at registration would not be enough, because the name can point somewhere else later.

**Known limitation:** an endpoint cannot be listed, changed or removed through the API. If a secret is lost or leaks, registering the address again gives a new one, but the old endpoint keeps sending its own copy of every event.

## Read the ledger

A merchant sees what the platform owes it, in each currency it has used:

```sh
curl http://localhost:8080/v1/balances -H "Authorization: Bearer $TOKEN"
```

```json
{ "data": [{ "currency": "BRL", "amount": 6600 }] }
```

This is the result of a payment of 10000 with a platform fee of 4%, followed by a refund of 3000. The amount is the sum of the ledger entries of the merchant, so it cannot disagree with them. It is negative when the merchant owes the platform, for example after a full refund, because the fee is not returned.

Admins see the journals behind it, the most recently recorded first. With `payment_id` the list has the journals of one payment and its refunds:

```sh
ADMIN_TOKEN=$(curl -s http://localhost:8080/connect/token \
  -d grant_type=client_credentials -d client_id=finance -d client_secret=local_only \
  -d scope=ledger:admin | sed -n 's/.*"access_token": *"\([^"]*\)".*/\1/p')

curl "http://localhost:8080/v1/ledger/journals?payment_id=<id>" -H "Authorization: Bearer $ADMIN_TOKEN"
```

```json
{
  "data": [
    {
      "id": "0199f3a4-1c08-7a63-b5e2-4d9f7c3a8e10",
      "event_type": "refund_succeeded",
      "source_id": "0199f3a3-e2b7-7f21-8d06-b1c5a9e43f78",
      "payment_id": "0199f3a2-5a20-7b03-9c1e-0d4b8f6a2e19",
      "occurred_at": "2027-01-01T12:02:00+00:00",
      "entries": [
        { "account": "merchant_payable", "merchant_id": "0199f3a1-02de-7c44-8f5b-93a7c1d0e6b8", "direction": "debit", "amount": 3000, "currency": "BRL" },
        { "account": "gateway_receivable", "merchant_id": null, "direction": "credit", "amount": 3000, "currency": "BRL" }
      ]
    },
    {
      "id": "0199f3a2-9b40-7d15-a3c8-6e1f0b7d4a52",
      "event_type": "payment_succeeded",
      "source_id": "0199f3a2-5a20-7b03-9c1e-0d4b8f6a2e19",
      "payment_id": "0199f3a2-5a20-7b03-9c1e-0d4b8f6a2e19",
      "occurred_at": "2027-01-01T12:00:00+00:00",
      "entries": [
        { "account": "gateway_receivable", "merchant_id": null, "direction": "debit", "amount": 10000, "currency": "BRL" },
        { "account": "merchant_payable", "merchant_id": "0199f3a1-02de-7c44-8f5b-93a7c1d0e6b8", "direction": "credit", "amount": 9600, "currency": "BRL" },
        { "account": "platform_fee_revenue", "merchant_id": null, "direction": "credit", "amount": 400, "currency": "BRL" }
      ]
    }
  ],
  "next_cursor": null
}
```

The `source_id` is the payment or refund that caused the journal. Lists return 20 rows, or up to 100 with `limit`. To get the next page, send `next_cursor` back as `cursor`.

## Settlement and reconciliation

An approved charge is a promise: the gateway still owes the money. Later it pays and sends a settlement file, which says how much it paid for each charge and what it kept as a fee. Importing that file answers two questions: did we receive everything we expected, and does the gateway agree with our records?

The file is a CSV with amounts in minor units:

```csv
gateway_reference,type,gross_amount,fee_amount,net_amount,currency,settled_at
ch_5d41402abc4b,charge,10000,250,9750,BRL,2027-01-15T12:00:00Z
re_7d793037a076,refund,3000,0,-3000,BRL,2027-01-15T12:00:00Z
```

Only admins can import files and read reports. They are separate clients with the scope `ledger:admin`, which merchants cannot request, and they have no access to merchant endpoints. After creating a few payments, ask the fake gateway for a file with some planted errors and import it:

```sh
docker compose exec -T fake-gateway \
  wget -qO- "http://127.0.0.1:8080/settlements?discrepancies=true" > settlement.csv

ADMIN_TOKEN=$(curl -s http://localhost:8080/connect/token \
  -d grant_type=client_credentials -d client_id=finance -d client_secret=local_only \
  -d scope=ledger:admin | sed -n 's/.*"access_token": *"\([^"]*\)".*/\1/p')

curl -i "http://localhost:8080/v1/settlements?provider=fake" \
  -H "Authorization: Bearer $ADMIN_TOKEN" \
  -H "Content-Type: text/csv" \
  --data-binary @settlement.csv

curl http://localhost:8080/v1/settlements/<id>/reconciliation -H "Authorization: Bearer $ADMIN_TOKEN"
```

The errors are only planted when there are at least three approved charges and refunds. Without `discrepancies=true` the file is correct, and `date=2027-01-15` limits it to one day in UTC.

Each line gets one result:

| Result | Meaning |
|---|---|
| `matched` | Amount and currency agree. The ledger moves the money from `gateway_receivable` to `cash`, less the gateway's fee |
| `amount_mismatch` | We have this charge or refund with another amount or currency |
| `missing_in_ledger` | We have no successful charge or refund with this reference |
| `already_settled` | An earlier line settled it |

The report also lists `missing_in_settlement`: charges and refunds of the provider that succeeded more than 2 days ago and are in no file. This part is calculated when the report is read, and it lists the 1,000 oldest. `Settlements__ExpectedWithin` changes the period. To see the operation that the example file leaves out without waiting, start the services with `SETTLEMENT_EXPECTED_WITHIN=00:00:00`.

- **A file is imported entirely or not at all.** If one line cannot be read, or its net amount is wrong, the answer is `422` with the line numbers and nothing is stored.
- **Nothing is settled twice.** The same file is rejected with `409` and the id of the first import. Imports run one at a time: one that waits more than 30 seconds for another gets `503` and can be sent again. In addition, a unique constraint in the ledger makes a second journal impossible.
- **Nothing is corrected automatically.** Only matching lines are posted. A person decides what to do about the rest.
- **Order does not matter.** A payment that was recovered late can be in a file before its success is recorded here. Every import checks the earlier `missing_in_ledger` lines of the same provider again.

A file can have up to 1 MB. Split a larger one into several files, each with the header.

## Observability

Docker Compose also starts Grafana, with the dashboard already loaded: open http://localhost:3000. Create some payments first, including `tok_declined` and `tok_timeout`.

![The Grafana dashboard, with no unbalanced journals, payments per minute, processing time, waiting time and webhook attempts](docs/images/dashboard.png)

### Follow one payment

A single trace covers the request to the API, the event in the outbox, RabbitMQ, the worker, the gateway and the gateway's notification. Most of that happens after the API has answered, so the outbox stores the trace context with the event, and the message carries it to the worker.

![One trace: the API answers in 9 ms, then the worker charges the payment at a gateway that takes 3 seconds](docs/images/trace.png)

Open a row of **Recent charges** to see it. To find a payment by its id, search in Explore, with Tempo:

```
{ span.payments_ledger.operation.id = "<id>" }
```

A payment that needed a later check, such as `tok_timeout`, has more than one trace. The check starts its own, and the search finds them all.

### Metrics

| Metric | Meaning |
|---|---|
| `payments_ledger.operations.finished` | Payments and refunds that succeeded or failed |
| `payments_ledger.operation.duration` | Time from the request to the final status |
| `payments_ledger.operations.open` | Payments and refunds that are pending or processing |
| `payments_ledger.operations.oldest_processing_age` | How long the oldest one has waited for the gateway |
| `payments_ledger.outbox.lag` | Age of the oldest event that was not published |
| `payments_ledger.webhook.attempts` | Webhooks delivered, to be retried, or failed for good |
| `payments_ledger.ledger.unbalanced_journals` | Always zero. The database prevents it, and this check proves it |

- **Results are counted after the commit**, so a result that was rolled back is never counted.
- **What is waiting is read from the database** every 15 seconds. The ledger check reads every entry, so it runs every 10 minutes (`Worker__LedgerCheckInterval`).
- **A value that cannot be read disappears** instead of staying at zero, because zero would look healthy.

### What is not collected

- Traces contain no payment tokens, access tokens, secrets or webhook addresses, which may include a merchant's token. A test searches every span for them. SQL appears without its values.
- Logs are not sent. They stay in the output of each service.
- Health checks and the worker's searches for new work create no traces.

Payments do not depend on any of this. Traces and metrics are sent in the background, and dropped if nobody receives them. Without `OTEL_EXPORTER_OTLP_ENDPOINT` nothing is sent. Any OpenTelemetry collector works, not only this Grafana image, which is meant for development.

## Simulate failures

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
