# Remit

[![CI](https://github.com/Premar19/remit/actions/workflows/ci.yml/badge.svg)](https://github.com/Premar19/remit/actions/workflows/ci.yml)

A payments service in .NET where a payment is **accepted instantly but settled
asynchronously**, using the transactional outbox pattern so that no payment is ever
lost or double-processed — even when a broker, a worker, or the database restarts
mid-flight.

Every one of its four failure-mode tests fails if you remove the single mechanism it
exists to prove. That is the point of the project: not that it works on the happy
path, but that it behaves correctly when things break.

---

## What it does

A client posts a payment request. The API validates it, writes the payment and an
outbox event **in one database transaction**, and returns `202 Accepted` immediately.
Everything after that is asynchronous:

```mermaid
sequenceDiagram
    participant Client
    participant API
    participant DB as SQL Server
    participant Relay
    participant MQ as RabbitMQ
    participant Ledger as Ledger consumer

    Client->>API: POST /payments
    API->>DB: Payment(Pending) + OutboxMessage — one transaction
    API-->>Client: 202 Accepted
    Relay->>DB: poll for unpublished outbox rows
    Relay->>MQ: publish event
    Relay->>DB: mark published
    MQ->>Ledger: deliver (at least once)
    Ledger->>DB: claim + double-entry postings + Settled — one transaction
```

The API never talks to the broker. It records intent and returns, so a broker outage
can never fail or slow a customer request.

---

## The five mechanics

These are the heart of the project. Each solves a specific distributed-systems problem.

1. **Transactional outbox.** The payment row and its event row are written by a single
   `SaveChangesAsync`, which EF Core wraps in one transaction. Crash anywhere and you
   have both or neither — never a payment nobody was told about, nor an announcement of
   a payment that rolled back.

2. **At-least-once relay.** A background service polls for unpublished outbox rows,
   publishes them to RabbitMQ, then marks them published. Because publish-then-mark can
   crash in between, a message may be delivered more than once. Losing a message is far
   worse than delivering it twice, so this is a deliberate trade — and it forces the
   next piece.

3. **Idempotent consumers.** Before doing any work, a consumer inserts a row into
   `ProcessedMessage` keyed on `(MessageId, ConsumerName)` **in the same transaction as
   its effect**. A duplicate delivery violates that primary key and the whole
   transaction is rejected, so duplicate delivery is harmless.

4. **Retry and dead-lettering.** Concurrency conflicts are retried with exponential
   backoff and jitter (Polly). A message that still cannot be handled is written to a
   `DeadLetter` table and acknowledged, so one poison message can neither be lost nor
   block the queue behind it.

5. **Compensation.** A settled payment is undone by posting **reversing entries**, never
   by deleting the originals. Both sides stay visible and the audit trail is intact —
   which is how real accounting works.

---

## The invariant that holds it together

**Balances are never stored.** An account's balance is the sum of its ledger entries, so
the ledger is the single source of truth and a stored balance can never drift from it.

The global invariant is that **ledger entries sum to zero in every currency**. The admin
dashboard surfaces this live: if it is ever false, money has appeared or vanished.

### Optimistic concurrency, and the subtle bit

Each `Account` has a `RowVersion`. When two payments hit the same account at once, only
one can commit; the other gets a concurrency conflict and retries against fresh state.

The subtlety: because balances are *derived* by summing entries, posting entries alone
would leave the account row untouched, EF would never put `RowVersion` in the `WHERE`
clause, and both payments could pass the same funds check and overdraw the account. So
posting a transfer **also writes to both account rows**, which arms the concurrency
check. There is a unit test that fails if that write is removed.

---

## The four proofs

Automated integration tests, each run end to end against a **real SQL Server and real
RabbitMQ** started by [Testcontainers](https://testcontainers.com) — not mocks.

| Proof | What it asserts |
| --- | --- |
| **Outbox survives outage** | 50 payments accepted with the pipeline offline; when it starts, all 50 settle exactly once — nothing lost, nothing duplicated. |
| **Duplicate delivery** | One event published 50× concurrently leaves exactly one ledger pair and one `ProcessedMessage` row. |
| **Concurrency** | 20 payments against a balance for 10 settle exactly 10, with no overdraft and a ledger still summing to zero. |
| **Compensation** | Reversing a settled payment adds two compensating entries, leaves the two originals in place, and restores the balance. |

They run in CI on every push.

---

## Architecture

Clean Architecture, with the dependency rule enforced by the build rather than by
convention — `Remit.Domain` has **zero package references**, so it physically cannot
depend on a database or a message broker.

```
Remit.slnx
├── src/
│   ├── Remit.Domain/          entities, value objects, invariants — no dependencies
│   ├── Remit.Application/      use cases, interfaces, DTOs
│   ├── Remit.Infrastructure/   EF Core, SQL Server, RabbitMQ, outbox relay, consumers
│   ├── Remit.Api/              REST endpoints (Minimal API), OpenAPI
│   ├── Remit.Workers/          the relay and consumers as background services
│   └── Remit.Admin/            Blazor Server operations dashboard
└── tests/
    ├── Remit.UnitTests/        domain invariants (41 tests)
    └── Remit.IntegrationTests/ the four proofs on Testcontainers (4 tests)
```

The **API** and the **Workers** are separate processes that communicate only through the
database and the broker, so they can be scaled and deployed independently.

### Data model

| Table | Purpose |
| --- | --- |
| `Account` | Name, currency, `RowVersion` for optimistic concurrency. No stored balance. |
| `LedgerEntry` | A signed amount posted to an account for a payment. Immutable. |
| `Payment` | Source, destination, amount, status, unique `IdempotencyKey`. |
| `OutboxMessage` | An event awaiting publication, written in the payment's transaction. |
| `ProcessedMessage` | `(MessageId, ConsumerName)` — makes consumers idempotent. |
| `DeadLetter` | A message that failed past its retries, kept for inspection and replay. |

---

## API

| Method | Route | Description |
| --- | --- | --- |
| `POST` | `/accounts` | Open an account in a single currency. |
| `GET` | `/accounts` | List accounts. |
| `POST` | `/payments` | Request a payment. Returns `202`; `200` if the idempotency key replays an earlier request. |
| `GET` | `/payments/{id}` | Fetch a payment and its status. |
| `POST` | `/payments/{id}/reverse` | Reverse a settled payment (compensation). |
| `GET` | `/health` | Liveness. |

---

## The dashboard

`Remit.Admin` is a Blazor Server app that reads the same database and refreshes every
second over its SignalR circuit. Three panels:

- **Ledger health** — the zero-sum invariant, live.
- **Accounts and recent payments** — derived balances and payment status.
- **Dead-letter queue** — failed messages, each with a **Replay** button that republishes
  the message under its original id.

---

## Running it locally

**Prerequisites:** [.NET 10 SDK](https://dotnet.microsoft.com/download) and Docker.

**1. Start the infrastructure:**

```bash
docker run -d --name remit-sql -p 1433:1433 \
  -e "ACCEPT_EULA=Y" -e "MSSQL_SA_PASSWORD=Your_Str0ng_Pw!" \
  mcr.microsoft.com/mssql/server:2022-latest

docker run -d --name remit-rabbit -p 5672:5672 -p 15672:15672 \
  -e RABBITMQ_DEFAULT_USER=remit -e RABBITMQ_DEFAULT_PASS=Your_Str0ng_Pw! \
  rabbitmq:4-management
```

**2. Point the apps at them** (via environment variables, per twelve-factor). The
connection string is set twice: `ConnectionStrings__Remit` is what the apps read at
runtime, and `REMIT_CONNECTIONSTRING` is what the EF design-time tooling reads when
applying migrations.

```bash
export ConnectionStrings__Remit="Server=localhost,1433;Database=Remit;User Id=sa;Password=Your_Str0ng_Pw!;TrustServerCertificate=True"
export REMIT_CONNECTIONSTRING="$ConnectionStrings__Remit"
export RabbitMq__UserName=remit
export RabbitMq__Password=Your_Str0ng_Pw!
```

**3. Create the database schema:**

```bash
dotnet tool restore
dotnet ef database update --project src/Remit.Infrastructure
```

**4. Run the three processes** (each in its own terminal):

```bash
dotnet run --project src/Remit.Workers                               # relay + consumers
dotnet run --project src/Remit.Api   --urls http://localhost:5080    # the REST API
dotnet run --project src/Remit.Admin --urls http://localhost:5090    # the dashboard
```

The RabbitMQ management UI is at `http://localhost:15672`.

---

## Testing

```bash
dotnet test tests/Remit.UnitTests          # fast, no Docker needed
dotnet test tests/Remit.IntegrationTests   # starts SQL Server + RabbitMQ via Docker
dotnet test                                 # everything
```

CI runs two jobs in parallel on every push: the unit tests (seconds), and the
integration tests on real containers (GitHub's runners ship with Docker). The build
treats warnings as errors and fails on any package with a known security advisory.

---

## Design decisions

**Why hand-rolled instead of MassTransit or a library?** To demonstrate the mechanics —
the outbox, idempotency, dead-lettering — rather than configure them away. In production
I would reach for MassTransit.

**Why is the status transition in the ledger consumer, not a separate one?** A payment is
marked `Settled` in the *same transaction* as its ledger entries. A separate status
consumer could mark a payment settled before its entries existed.

**Single currency per payment.** Enforced as a domain invariant: source, destination, and
amount must share a currency. The zero-sum check is nonetheless computed *per currency*,
so the model is ready for multi-currency without the invariant silently lying.

**One relay instance.** Running several would publish rows twice; the fix
(`UPDATE ... WITH (UPDLOCK, READPAST)` to claim a batch) is noted in the relay and worth
adding only once a single relay is actually the bottleneck.

---

## Not done (on purpose)

Being clear about the edges:

- **No deployment.** No Dockerfiles, Compose, or Kubernetes manifests yet. The services
  are twelve-factor and process-separated, so they are ready for it, but it is not built.
- **No authentication.** The API is open; auth would be the next layer.
- The dashboard is **read-only plus replay**; it is not a full back office.

---

## Tech stack

.NET 10 · C# · ASP.NET Core Minimal APIs · EF Core · SQL Server · RabbitMQ · Polly ·
Blazor Server · xUnit · Testcontainers · Docker · GitHub Actions
