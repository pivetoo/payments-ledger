# Payments Ledger API: Design

- **Status:** draft, awaiting review
- **Date:** 2026-12-30

Items marked **[Proposed]** are open for review. Everything else is a settled decision or follows directly from one.

## 1. Intent

An API that accepts charges, processes them through a payment gateway, records every movement in a double-entry ledger, notifies merchants through webhooks, and reconciles against the gateway's settlement file.

This is a portfolio project. It has to demonstrate **correctness under failure**: no duplicate charge, no lost cent, no lost event, even when a process dies halfway through.

### Goals

- Anyone can run the whole system with one command and see it survive the failure scenarios.
- Every correctness claim is backed by an automated test against a real database and broker.
- The design is small enough to be explained in an interview.

### Non-goals (v1)

Subscriptions, separate authorization and capture, chargebacks, merchant payouts, currency conversion, a web UI, merchant onboarding, Kubernetes, Kafka, Redis, microservices, event sourcing.

### Anti-goals

- Looking production-certified. The README states that this is a study project, is not PCI certified, and must not process real payments.
- Publishing performance numbers that were not measured.
- Adding infrastructure that no requirement needs.

## 2. Approaches considered

| Approach | Trade-off | Outcome |
|---|---|---|
| Synchronous charge inside the HTTP request | Simplest, but a slow gateway holds requests open and a crash leaves the client without an answer | Rejected |
| **Modular monolith, `Api` + `Worker`, transactional outbox** | More moving parts than one process, but isolates the gateway and makes failure handling explicit | **Chosen** |
| Microservices | Independent scaling, at the cost of distributed transactions around the ledger | Rejected |

The outbox is hand-written on top of `RabbitMQ.Client` instead of using MassTransit, because the mechanism itself is part of what the project demonstrates.

## 3. Technology

| Concern | Choice |
|---|---|
| Runtime | .NET 10, ASP.NET Core Minimal APIs, OpenAPI |
| Database | PostgreSQL, EF Core, migrations |
| Messaging | RabbitMQ, `RabbitMQ.Client` |
| Authentication | OAuth 2.0 client credentials, JWT |
| Errors | Problem Details (RFC 9457) |
| Tests | xUnit, Testcontainers, k6 |
| Observability | OpenTelemetry, Grafana |
| Delivery | Docker Compose, GitHub Actions |

**Conventions**

- All code, commits, database objects, API fields, logs and documentation are in English.
- Database objects use `snake_case`; C# follows standard .NET naming.
- Money is an integer number of minor units (`long` / `bigint`) plus an ISO 4217 currency. v1 accepts `BRL` and `USD`, both with two decimal places.
- Identifiers are UUID v7. Timestamps are UTC, stored as `timestamptz`.

## 4. Architecture

```text
 Merchant ──HTTP──> Api ──┐                      ┌──> Gateway (fake or Stripe)
                          │ one transaction      │
                          v                      │
                     PostgreSQL <──────────── Worker ──signed webhook──> Merchant
                          │                      ^
                          └─ outbox ─> RabbitMQ ─┘
```

| Project | Responsibility |
|---|---|
| `PaymentsLedger.Api` | HTTP endpoints, authentication, validation, idempotency |
| `PaymentsLedger.Worker` | Outbox publisher, message consumers, recovery sweep, webhook dispatcher |
| `PaymentsLedger.Domain` | Entities, state transitions, fee and ledger rules. No infrastructure dependencies |
| `PaymentsLedger.Infrastructure` | EF Core, RabbitMQ, gateway adapters, encryption |
| `FakeGateway` | Standalone process that simulates a gateway |

```text
src/                       the five projects above
tests/
  PaymentsLedger.UnitTests/
  PaymentsLedger.IntegrationTests/
load/                      k6 scripts
docs/
docker-compose.yml
```

## 5. Invariants

These rules drive every design choice and every test.

1. **Every journal balances.** Debits equal credits per currency, enforced in code and in the database.
2. **The ledger is append-only.** No `UPDATE` or `DELETE`. Corrections are new, reversing journals.
3. **All or nothing.** A status change, its journal and its outbox event commit in one transaction.
4. **Requests are idempotent.** See section 8.
5. **Refunds never exceed the amount paid**, including concurrent refunds.
6. **A timeout is not a decline.** Without a definite answer, the payment stays in `processing`.
7. **Never charge again without looking up first.** Every gateway call carries our own identifier as the reference.
8. **Delivery is at least once.** Consumers deduplicate by event id.
9. **Status only moves forward.** An invalid transition is an error, never silently ignored.
10. **No real card data.** The system only handles test tokens.

## 6. Ledger

### Accounts

| Account | Type | Meaning | Scope |
|---|---|---|---|
| `gateway_receivable` | Asset | Owed to the platform by the gateway | Currency |
| `cash` | Asset | Already settled | Currency |
| `merchant_payable` | Liability | Owed to the merchant by the platform | Merchant and currency |
| `platform_fee_revenue` | Revenue | Fee charged to the merchant | Currency |
| `gateway_fee_expense` | Expense | Fee charged by the gateway | Currency |

### Journals

Example: a charge of 100.00 with a 4% platform fee and a 2.50 gateway fee, then a partial refund of 30.00.

| Event type | Debit | Credit |
|---|---|---|
| `payment_succeeded` | `gateway_receivable` 100.00 | `merchant_payable` 96.00, `platform_fee_revenue` 4.00 |
| `payment_settled` | `cash` 97.50, `gateway_fee_expense` 2.50 | `gateway_receivable` 100.00 |
| `refund_succeeded` | `merchant_payable` 30.00 | `gateway_receivable` 30.00 |
| `refund_settled` **[Proposed]** | `gateway_receivable` 30.00 | `cash` 30.00 |

`refund_settled` is needed to bring `gateway_receivable` back to zero after the gateway deducts the refund from a settlement. If the gateway charges a fee on the refund, the journal also debits `gateway_fee_expense` and credits `cash` by that fee.

### Rules

- Fees are stored in basis points (4% = 400): `fee = (amount * fee_bps + 5000) / 10000`, using integer division, which rounds half a cent up.
- The merchant receives `amount - fee`, so no rounding remainder can exist.
- `fee_bps` is between 0 and 10000. The fee is calculated and stored when the payment is created, so later rate changes do not affect it.
- Zero-value entries are omitted, because every entry amount must be positive.
- The platform fee is not returned on refunds. A merchant balance may become negative.
- `gateway_receivable` may become negative when a refund happens after settlement. The next settlement offsets it.
- A balance is the sum of its entries. A stored balance table is only added if load tests show it is needed.

### Database enforcement

- A `DEFERRABLE INITIALLY DEFERRED` constraint trigger verifies at commit that every journal touched by the transaction has entries and balances per currency. It fires on inserts into both journals and entries.
- Entries can only be inserted in the transaction that created their journal, so a committed journal can never grow.
- Triggers reject `UPDATE`, `DELETE` and `TRUNCATE` on journals and entries.
- An entry's currency must match its account's currency, through a composite foreign key.
- A unique constraint on (`event_type`, `source_id`) is the last barrier against double posting. `source_id` is the payment or refund id.

## 7. Payment and refund processing

### States

```text
Payment:  pending -> processing -> succeeded | failed
Refund:   pending -> processing -> succeeded | failed
```

"Refunded" and "partially refunded" are not statuses. They are derived from `refunded_amount`.

### Charge flow

1. The API validates the token, the body and the `Idempotency-Key`.
2. In one transaction it stores the idempotency record, the `pending` payment and a `payment.created` outbox message, then returns `202`.
3. The publisher reads the outbox with `FOR UPDATE SKIP LOCKED`, publishes with publisher confirms and marks the message as published.
4. The worker consumes the message, moves the payment to `processing` and commits.
5. Outside any transaction, it calls the gateway with the payment id as reference.
6. In a new transaction it locks the payment row, records the result, the journal (if approved), the outbox event and the inbox record.
7. The webhook dispatcher notifies the merchant.

**The inbox record is written in step 6, not step 4.** If it were written in step 4, a crash during the gateway call would make the redelivered message look like a duplicate, and nothing would finish the payment.

### Recovering from uncertainty

| Situation | Behavior |
|---|---|
| Message redelivered, payment already final | Acknowledge, no effect |
| Message redelivered, payment in `processing` | Look up at the gateway, then decide |
| Timeout, connection error or 5xx | Keep `processing`, write the inbox record, acknowledge, leave it to the recovery sweep |
| Lookup finds a result | Record it |
| Lookup returns `not_found` | Submit again **with the same reference** |
| Lookup returns `unknown` | Keep `processing` and check again later |

"Not found" does not prove that the original request will never arrive; it may still be in flight. The adapter contract therefore requires the gateway to treat the reference as an idempotency key: two submissions with one reference can never produce two charges. The lookup avoids unnecessary submissions, and the reference makes the remaining race safe.

The recovery sweep looks for payments and refunds in `processing` whose `next_check_at` has passed. **[Proposed]** The first check happens after 1 minute, with exponential backoff up to 1 hour. A payment is never failed automatically because of its age; old ones are exposed as a metric. If the gateway never gives a definite answer, the payment stays in `processing`, and a stuck refund keeps its amount reserved. v1 has no operator action to resolve this; it is a documented limitation.

The worker, the sweep and the inbound gateway webhook all record results through the same operation. It locks the row and applies these rules: same final result is a no-op, a conflicting final result is logged as an error and changes nothing. A gateway that reverses a refund after reporting it as successful is therefore detected but not corrected in v1.

### Refunds

Refunds follow the same flow, with the refund id as the gateway reference.

- Only `succeeded` payments can be refunded. Otherwise the API returns `409`.
- Omitting `amount` refunds everything that remains.
- **[Proposed]** The payment has two counters: `refunded_amount` (succeeded) and `refund_reserved_amount` (in progress). Creating a refund locks the payment row and reserves the amount. Success moves it to `refunded_amount`; failure releases it.
- A check constraint guarantees `refunded_amount + refund_reserved_amount <= amount`, so the database also enforces invariant 5. Exceeding it returns `422`.

## 8. API

| Method and route | Purpose | Caller |
|---|---|---|
| `POST /connect/token` | Issue an access token | Merchant, admin |
| `POST /v1/payments` | Create a charge (requires `Idempotency-Key`) | Merchant |
| `GET /v1/payments/{id}` | Get a payment | Merchant |
| `GET /v1/payments` | List, with status filter and cursor | Merchant |
| `POST /v1/payments/{id}/refunds` | Full or partial refund (requires `Idempotency-Key`) | Merchant |
| `GET /v1/refunds/{id}` | Get a refund | Merchant |
| `GET /v1/balances` | `merchant_payable` balance per currency | Merchant |
| `POST /v1/webhook-endpoints` | Register a URL and return its secret once | Merchant |
| `GET /v1/webhook-deliveries` | List deliveries and failures | Merchant |
| `POST /v1/webhook-deliveries/{id}/retry` | Send again | Merchant |
| `GET /v1/ledger/journals` | List journals, filterable by payment | Admin |
| `POST /v1/settlements` | Import a settlement CSV | Admin |
| `GET /v1/settlements/{id}/reconciliation` | Reconciliation report | Admin |
| `POST /v1/gateway-webhooks/{provider}` | Receive signed gateway notifications | Gateway |
| `GET /health/live`, `GET /health/ready` | Health checks | Infrastructure |

### Example

```http
POST /v1/payments
Authorization: Bearer <token>
Idempotency-Key: order-1042

{
  "amount": 10000,
  "currency": "BRL",
  "payment_token": "tok_success",
  "reference": "order-1042"
}
```

```http
HTTP/1.1 202 Accepted
Location: /v1/payments/0199f3a2-7c11-7e90-b1d4-2f6a9c0e5b77

{
  "id": "0199f3a2-7c11-7e90-b1d4-2f6a9c0e5b77",
  "status": "pending",
  "amount": 10000,
  "refunded_amount": 0,
  "currency": "BRL",
  "reference": "order-1042"
}
```

### Authentication

- **[Proposed]** OpenIddict, hosted in the API, issues the tokens. Clients come from seed data.
- Tokens carry the merchant id. Merchant and admin access use separate scopes.
- A resource that belongs to another merchant returns `404`.

### Idempotency

| Case | Response |
|---|---|
| Same key, same request | The stored response |
| Same key, different request | `422` |
| Same key, first request still running | `409` |

- Keys are scoped to the merchant. The request hash covers method, path and body.
- The handler takes a transaction-level PostgreSQL advisory lock on merchant and key without waiting. Failing to get it returns `409`. The lock disappears with the transaction, so a crash cannot leave a key stuck.
- Only accepted requests are stored. A rejected request can be corrected and sent again with the same key.
- **[Proposed]** Keys expire after 24 hours. After that, reusing a key creates a new operation.

## 9. Data model

| Table | Main columns | Key constraints |
|---|---|---|
| `merchants` | `id`, `name`, `fee_bps` | `fee_bps` between 0 and 10000 |
| `idempotency_keys` | `merchant_id`, `key`, `request_hash`, `response_status`, `response_body`, `expires_at` | Primary key (`merchant_id`, `key`) |
| `payments` | `id`, `merchant_id`, `amount`, `fee_amount`, `currency`, `reference`, `payment_token`, `status`, `refunded_amount`, `refund_reserved_amount`, `provider`, `gateway_reference`, `failure_code`, `next_check_at`, `created_at` | `amount > 0`; refund check from section 7; unique (`provider`, `gateway_reference`) |
| `refunds` | `id`, `payment_id`, `amount`, `status`, `gateway_reference`, `failure_code`, `next_check_at`, `created_at` | `amount > 0` |
| `ledger_accounts` | `id`, `code`, `type`, `merchant_id`, `currency` | Unique (`code`, `merchant_id`, `currency`), `NULLS NOT DISTINCT` |
| `ledger_journals` | `id`, `event_type`, `source_id`, `occurred_at` | Unique (`event_type`, `source_id`) |
| `ledger_entries` | `id`, `journal_id`, `account_id`, `direction`, `amount`, `currency` | `amount > 0`; append-only |
| `outbox_messages` | `id`, `type`, `payload`, `trace_context`, `created_at`, `published_at`, `attempts` | Partial index on unpublished rows |
| `inbox_messages` | `consumer`, `message_id`, `processed_at` | Primary key (`consumer`, `message_id`) |
| `webhook_endpoints` | `id`, `merchant_id`, `url`, `secret_encrypted`, `active` | |
| `webhook_deliveries` | `id`, `endpoint_id`, `event_id`, `payload`, `status`, `attempts`, `next_attempt_at`, `last_response_code` | Unique (`endpoint_id`, `event_id`) |
| `settlements` | `id`, `provider`, `file_hash`, `imported_at` | Unique `file_hash` |
| `settlement_lines` | `id`, `settlement_id`, `gateway_reference`, `type`, `gross_amount`, `fee_amount`, `net_amount`, `currency`, `settled_at`, `result` | |

OpenIddict adds its own tables. `gateway_reference` is always the identifier assigned by the gateway; the reference we send is our payment or refund id.

## 10. Gateway

### Adapter contract

The domain depends on one interface with four operations: charge, refund, look up by our reference, and verify an inbound webhook. Results are `approved`, `declined`, `not_found` or `unknown`. `unknown` covers every case without a definite answer. An adapter returns `not_found` only when submitting again with the same reference is safe; otherwise it returns `unknown`. This keeps provider-specific rules out of the domain.

Configuration selects the provider for **new** payments only. Refunds, lookups and recovery always use the provider stored on the payment, because asking the wrong gateway could return `not_found` and cause a second charge.

### Fake gateway

A separate process in Docker Compose. The token selects the behavior:

| Token | Behavior |
|---|---|
| `tok_success` | Approves |
| `tok_declined` | Declines |
| `tok_slow` | Approves after a few seconds |
| `tok_timeout` | **Approves, but never responds** |
| `tok_error` | Returns 500 on the first attempts, without charging |
| `tok_duplicate_webhook` | Approves and notifies twice |

It sends one signed webhook for each final charge or refund result, twice for `tok_duplicate_webhook`. `tok_timeout` sends none, so that scenario is resolved by lookup and not by a notification.

It is idempotent by reference, supports lookup by reference, exposes the number of charges per reference for tests, and generates the daily settlement CSV with optional planted discrepancies.

`tok_timeout` is the most important scenario: it is where a poorly built system charges twice.

### Stripe

The last milestone adds a Stripe adapter, in test mode only. Settlement import remains limited to the CSV format in section 12.

Stripe has two constraints the adapter must handle: its search is eventually consistent, and its idempotency keys expire. The adapter must therefore never treat an empty search as proof that no charge exists, and must return `unknown` once the key may have expired. Exact limits are checked against Stripe's documentation when that milestone is planned.

## 11. Outbound webhooks

- Events: `payment.succeeded`, `payment.failed`, `refund.succeeded`, `refund.failed`.
- A consumer creates one delivery per active endpoint. The dispatcher claims due deliveries for a limited time, sends them outside any transaction and records the result.
- The signature is HMAC-SHA256 over `timestamp.body`, sent in a header with the timestamp. Every attempt is signed again with a new timestamp.
- Any `2xx` is success. Redirects are not followed.
- **[Proposed]** 8 attempts over about 24 hours, with delays of 1 min, 5 min, 30 min, 2 h, 4 h, 7 h and 10 h, plus random jitter. After that the delivery is `failed`.
- A manual retry makes one new attempt immediately. A delivery that is still pending returns `409`.
- Outside local development only `https` URLs are accepted. Internal addresses are blocked when the connection is opened, after DNS resolution, to prevent SSRF through DNS rebinding.
- Secrets are encrypted at rest with a key supplied through an environment variable.
- Merchants may receive an event more than once and in any order. The README explains how to deduplicate by event id.

## 12. Settlement and reconciliation

CSV columns: `gateway_reference,type,gross_amount,fee_amount,net_amount,currency,settled_at`.

- `type` is `charge` or `refund`. Amounts are in minor units; gross and fee are never negative.
- Net is `gross - fee` for charges and `-(gross + fee)` for refunds.
- The request names the provider that produced the file.
- An import is atomic: a malformed file is rejected with `422` and nothing is stored. Importing the same file again returns `409`.

| Result | Meaning |
|---|---|
| `matched` | Amount and currency agree. Posts the settlement journal |
| `amount_mismatch` | Present on both sides with a different amount or currency |
| `missing_in_ledger` | In the file, but with no successful payment or refund in the ledger |
| `already_settled` **[Proposed]** | A previous line already settled this payment or refund |

`already_settled` covers a repeated line in a different file, which `file_hash` cannot detect. Without it, the line would violate the ledger's unique constraint and abort the import.

The report also lists `missing_in_settlement`: successful payments and refunds that have not appeared in any file within the expected period. **[Proposed]** The period is 2 days, configurable.

Discrepancies are only reported. v1 makes no automatic adjustment.

**[Proposed]** Each import also re-evaluates earlier `missing_in_ledger` lines from the same provider. A payment recovered after a timeout can appear in a settlement file before its success is recorded here; without this step it would never be settled in the ledger.

## 13. Security

- Secrets come only from environment variables. CI scans for secrets from the first commit.
- Logs never contain tokens, secrets or authentication bodies.
- Inbound gateway webhooks are rejected unless their signature is valid.
- Only Stripe test keys are accepted; the application refuses to start with a live key.

## 14. Testing

Integration tests use real PostgreSQL and RabbitMQ through Testcontainers. In-memory databases are not used.

| Test | Proves |
|---|---|
| 100 concurrent requests with the same key | One payment, one gateway charge, one journal. Every response is `202` or `409` |
| `tok_timeout` with message redelivery | One charge |
| Worker killed between the gateway call and the commit | The payment finishes correctly after restart |
| 10 concurrent refunds exceeding the amount | The total never exceeds the amount paid |
| RabbitMQ unavailable for a while | No event is lost |
| The same event delivered twice | One effect |
| Attempt to change an entry, or add one to a committed journal | The database rejects it |
| The same settlement imported twice | The second is rejected |
| Settlement imported before the payment's success is recorded | The next import settles it |
| Merchant A requests merchant B's data | `404` |
| Thousands of random operations | Total debits equal total credits |

**Load:** a k6 scenario creates and reads payments, recording payments per second, p95 and p99 along with the machine's specification. After the run, a check confirms that the ledger balances and no payment was charged twice.

## 15. Observability

- One trace follows a payment through the API, outbox, RabbitMQ, worker and gateway. The outbox stores the trace context to keep it connected.
- Metrics: payments by status, processing time, outbox lag, age of the oldest `processing` payment, webhook failures and unbalanced journals (always zero).
- One Grafana dashboard is versioned in the repository.

## 16. Milestones

| # | Delivers | Done when |
|---|---|---|
| 0 | Skeleton, Compose, CI, health checks | Starts with one command and CI passes |
| 1 | Ledger: accounts, journals, balances | The database rejects an unbalanced journal |
| 2 | Authentication, charges, idempotency, outbox, worker, `tok_success` | The 100-request test passes |
| 3 | Declines, slowness, timeouts, crashes, inbound gateway webhooks | Timeout and crash tests pass |
| 4 | Refunds | The concurrent refund test passes |
| 5 | Webhooks | Delivers, retries and resends |
| 6 | Settlement and reconciliation | Planted discrepancies appear in the report |
| 7 | Observability and load | Dashboard and measured numbers in the README |
| 8 | Stripe adapter in test mode | Changing the provider does not change the domain |

Every milestone leaves the project working. **[Proposed]** Milestones 0 to 3 form the first version worth presenting.

### v1 is complete when

- `docker compose up` starts everything with sample data.
- All tests in section 14 pass in CI.
- The README includes a diagram, a five-minute quick start, design decisions, measured numbers and known limitations.
- A video of up to two minutes shows `tok_timeout` completing without a double charge.

## 17. Decisions to confirm

| Topic | Proposal | Section |
|---|---|---|
| Token issuer | OpenIddict inside the API | 8 |
| Webhook retries | 8 attempts over about 24 hours | 11 |
| Idempotency key lifetime | 24 hours | 8 |
| `missing_in_settlement` period | 2 days, configurable | 12 |
| First check of a stuck payment | 1 minute, configurable | 7 |
| License | MIT | |
| Live demo | Video only in v1 | 16 |
| `refund_settled` journal | Add | 6 |
| `refund_reserved_amount` column | Add | 7 |
| `already_settled` result | Add | 12 |
| Re-evaluating `missing_in_ledger` lines | On each import | 12 |
| Payments the gateway never resolves | Documented limitation in v1 | 7 |
| Refunds reversed by the gateway after success | Documented limitation in v1 | 7 |

## 18. Left to the implementation plan

Class design inside each project, exchange and queue names, batch sizes and polling intervals, HTTP timeouts, page sizes, exact error codes, and package versions.
