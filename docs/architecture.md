# Architecture

This document describes the intended design of the first version. The reasons behind each choice are in the [decision records](adr/README.md).

## Overview

The local system is one .NET process and one PostgreSQL database. The public demo has only the web app and a set of files.

```mermaid
flowchart LR
    subgraph local [Local system]
        V[Customer or operator] --> W[Web app]
        W --> API[API]
        API --> WA[Wallet]
        API --> RE[Reconciliation]
        WA --> L[Ledger]
        RE --> L
        L -->|entries and events| DB[(PostgreSQL)]
        DB -->|pending events| DI[Dispatcher]
        DI --> N[Notifications]
        N --> DB
        F[Provider statement file] --> RE
    end
    subgraph pages [Public demo on GitHub Pages]
        DV[Demo visitor] --> DW[Web app]
        DW --> R[Recorded responses]
    end
    API -.->|record command| R
```

The API, the dispatcher and the page are served by the same process. Nothing needs them apart, and one process is easier to run and to explain.

## Repository layout

| Path | Responsibility |
|---|---|
| `src/Ledger` | Accounts, transactions, entries and events. The only code that posts. Does not know about HTTP, customers or statements |
| `src/Wallet` | Customers, transfers, deposits, withdrawals, statement of the account and notifications |
| `src/Reconciliation` | Import of provider statements, pairing, differences and their resolution |
| `src/Api` | HTTP, session, idempotency keys and the files of the page; also runs the dispatcher |
| `src/Database` | Migrations, seed and the command that checks the ledger |
| `tests/Unit` | Rules that need no database, such as reading a statement file |
| `tests/Integration` | Guarantees, concurrency and the API, with a real PostgreSQL |
| `tools/Workloads` | Commands that run simultaneous transfers, measure and record |
| `web` | React interface, used by both the local system and the demo |
| `db` | Script that creates the database roles |
| `infra` | Ansible playbook, backup and restore drill |
| `compose.yaml` | The local system |

## Boundaries between modules

```mermaid
flowchart TD
    Api --> Wallet
    Api --> Reconciliation
    Api --> Ledger
    Wallet --> Ledger
    Reconciliation --> Ledger
```

- The arrows are project references, so the compiler refuses any other direction.
- Each module has its own database schema: `ledger`, `wallet`, `reconciliation` and `api`. A module writes only to its own.
- Money moves only through one method of the Ledger, which receives an open database transaction. Transfers, deposits and adjustments use the same path.
- Wallet and Reconciliation may read `ledger` tables in a join. Forbidding it would mean copying data or making many small queries.

Modules are a boundary of organization, not of security: all of them use the same database role.

## Data model

```mermaid
erDiagram
    ACCOUNTS ||--o{ ENTRIES : has
    TRANSACTIONS ||--|{ ENTRIES : "has two or more"
    TRANSACTIONS ||--|| OUTBOX : announces
    CUSTOMERS ||--|| ACCOUNTS : owns
    CUSTOMERS ||--o{ NOTIFICATIONS : receives
    STATEMENTS ||--|{ STATEMENT_LINES : contains
    STATEMENT_LINES |o--o| PAIRS : "paired in"
    TRANSACTIONS |o--o| PAIRS : "paired in"
    DIFFERENCES }o--o| STATEMENT_LINES : "about"
    DIFFERENCES }o--o| TRANSACTIONS : "about"
    DIFFERENCES |o--o| TRANSACTIONS : "resolved by"

    ACCOUNTS {
        uuid id PK
        text kind "customer, settlement, fees, suspense"
        bigint balance "changed only by a trigger"
    }
    TRANSACTIONS {
        uuid id PK
        text kind "transfer, deposit, withdrawal, adjustment"
        smallint entry_count "checked at commit"
        date business_date
        text external_reference UK "provider reference, when there is one"
        text actor
        text description
        timestamptz created_at
    }
    ENTRIES {
        bigint id PK
        uuid transaction_id FK
        uuid account_id FK
        bigint amount "cents, never zero"
        bigint balance_after "filled by a trigger"
    }
    OUTBOX {
        bigint id PK
        jsonb payload
        int attempts
        timestamptz next_attempt_at
        timestamptz delivered_at
    }
    NOTIFICATIONS {
        bigint event_id PK
        uuid customer_id PK
        text message
    }
    DIFFERENCES {
        uuid id PK
        text kind
        bigint amount "cents, with sign"
        text status "open or resolved"
        text reason
    }
```

The table `api.idempotency_keys` is not in the diagram because it refers to requests, not to money. Its primary key is the actor and the key, and it keeps a fingerprint of the request, the status and the body of the answer.

### Signs

A positive entry increases what the wallet owes to the owner of the account. A negative entry decreases it. So the balance of a customer is the sum of the entries, without any conversion.

| Operation | Customer who pays | Customer who receives | Settlement account |
|---|---|---|---|
| Deposit of 100.00 | | +10000 | -10000 |
| Transfer of 30.00 | -3000 | +3000 | |
| Withdrawal of 20.00 | -2000 | | +2000 |

The settlement account mirrors the money held by the provider, with the opposite sign. Its balance is normally negative, and the sum of all accounts is always zero ([ADR 0004](adr/0004-ledger-model.md)).

## Path of a transfer

```mermaid
sequenceDiagram
    participant W as Web app
    participant A as API
    participant L as Ledger
    participant D as PostgreSQL
    W->>A: POST /transfers with Idempotency-Key
    A->>A: Read customer from session, validate
    A->>D: BEGIN and insert the key
    alt Key already used
        D-->>A: Conflict, after waiting for the first request
        A-->>W: Stored answer, or 422 if the request is different
    else New key
        A->>L: Post the transfer
        L->>D: Lock both accounts, in order of id
        D-->>L: Current balances
        L->>D: Insert transaction, entries and event
        Note over D: Trigger updates the balances
        A->>D: Store the answer and COMMIT
        Note over D: Deferred trigger checks count and zero sum
        A-->>W: 201 with the transaction
    end
```

One database transaction contains everything: the key, the money, the event and the answer. Either all of it exists or none of it does.

When the balance is too low, the Ledger stops after reading the balances. The refusal is stored with the key and committed, so repeating the request gives the same refusal.

## Who enforces what

The application gives clear answers. The database makes the wrong state impossible to save.

| Rule | Application | Database |
|---|---|---|
| A transaction adds up to zero | Builds both entries from one amount | Deferred constraint trigger, at commit |
| A saved transaction does not gain entries | | The same trigger compares the number of entries with the one declared |
| A customer account is never below zero | Checks after locking and answers 422 | `CHECK` constraint |
| The balance equals the entries | | Trigger on insertion; the application role cannot write balances |
| Nothing is edited or deleted | Has no code for it | No grant for the application role, and a trigger that also refuses the owner |
| No deadlock | | One function locks accounts, always in the same order |
| One effect per key | Compares the request | Primary key on actor and key |

There are four functions in the database: lock accounts, apply an entry, check a transaction and refuse a change ([ADR 0006](adr/0006-database-guarantees.md)).

## API

| Method and path | Who | Purpose |
|---|---|---|
| `POST /api/v1/session`, `DELETE /api/v1/session` | Anyone | Enter as a customer or as the operator, and leave |
| `GET /api/v1/customers` | Anyone | Names for the entry page and for choosing who receives |
| `GET /api/v1/account` | Customer | Balance |
| `GET /api/v1/account/entries` | Customer | Statement, newest first, with a cursor |
| `GET /api/v1/transactions/{id}` | Customer in it, operator | Both sides of a transaction |
| `GET /api/v1/notifications` | Customer | Transfers received |
| `POST /api/v1/transfers`, `/deposits`, `/withdrawals` | Customer | Move money; the key is required |
| `GET /api/v1/operator/overview` | Operator | State of the ledger, events and differences |
| `POST /api/v1/operator/checks` | Operator | Check the whole ledger |
| `GET` and `POST /api/v1/operator/statements` | Operator | List and import |
| `GET /api/v1/operator/differences` | Operator | Open and resolved differences |
| `POST /api/v1/operator/differences/{id}/resolution` | Operator | Resolve with a new transaction; the key is required |
| `GET /api/v1/health` | Anyone | Process and database are working |

- Success returns the resource. Errors use problem details ([RFC 9457](https://www.rfc-editor.org/rfc/rfc9457)) with a stable `code`, such as `insufficient_funds`.
- Something that belongs to another customer answers 404, so that its existence is not revealed.
- The build generates the OpenAPI document, and the TypeScript types of the page come from it.

## Trust boundaries

The browser and the statement file are untrusted input. The database also does not trust the application: a mistake in the code must not save wrong money.

| Threat | Control |
|---|---|
| A customer uses or reads the account of another | The account comes from the session and is never a parameter; the operator endpoints require the operator role |
| The same transfer is sent twice | Required idempotency key, stored in the same transaction as the money |
| Simultaneous requests spend the same balance | Rows locked before the balance is read, and a `CHECK` constraint behind it |
| A mistake in the code creates or loses money | Zero sum, balance and immutability enforced by the database |
| History is edited to hide something | The application role can only add, and a trigger refuses changes by the owner |
| SQL injection | Values are always parameters |
| A malicious or broken statement file | Limited size and number of lines, strict format, and totals that must match; refused as a whole |
| Another site, or another project on `localhost`, sends requests with the cookie | `SameSite=Strict`, unknown `Host` refused, and `Origin` checked, because ports of the same host count as the same site |
| Many requests exhaust the connections | Limits for lock waits, statements and requests in progress. The excess waits in a short queue and then receives 429 |
| Errors that reveal internals | The browser receives a code and a request identifier; details stay in the logs |
| Secret in the repository or in CI | No secret in CI, a secret scan over the whole history, and no default in the playbook |
| Compromised dependency or action | Lock files, actions pinned by commit, dependency scanning |

Not covered: whoever has the owner role can disable the triggers, and a superuser can do anything. The application never receives these passwords. Entering without a password is a simulation ([ADR 0010](adr/0010-session-without-password.md)), so the system listens only on the machine itself.

## When something fails

| Failure | Behavior |
|---|---|
| Process or connection dies before the commit | PostgreSQL undoes everything, including the key. Repeating is a new request |
| Connection dies after the commit | The money moved once. Repeating the key returns the stored answer |
| An account stays locked for more than 2 seconds | 503 with `Retry-After`; nothing was saved |
| The first request with the same key takes more than 2 seconds | 409 with `Retry-After` |
| A trigger or constraint refuses the transaction | 500 and an error in the log. It means a mistake in the code, never in the request |
| Database down | 503, and the health check fails |
| Notification fails | The event is tried again with a growing interval, up to once an hour. The transfer is not affected |
| Dispatcher dies after delivering | The event is delivered again and the repeated notification is ignored |
| The check of the ledger finds a problem | The operator view shows the accounts and transactions involved. Nothing is corrected automatically |

## Observability

- Logs are structured and have the request identifier, the actor, the transaction and the outcome. They do not have descriptions or the body of requests.
- The same request identifier appears in the error shown by the page.
- The operator view shows the result of the last check, events waiting and the age of the oldest one, and open differences.
- ASP.NET Core and Npgsql already publish metrics that `dotnet-counters` reads during development. There is no metrics server: nobody would look at it.

## Testing strategy

| Level | What it proves |
|---|---|
| Unit | Reading of files and amounts, pairing and fingerprint of requests |
| Database guarantees | Plain SQL with the real application role tries to break each rule of the table above and is refused |
| Concurrency | See below |
| API | Permissions, error codes and the whole flow over HTTP |
| Web | Components and API client; the main flows in a real browser, with accessibility checks |
| System | The README command on a clean machine, the restore drill and the playbook |

Concurrency is the main challenge, so these tests are the heart of the project:

| Test | Expected |
|---|---|
| 100 simultaneous transfers of 10.00 from an account with 500.00 | Exactly 50 pass, 50 are refused, balance zero |
| Transfers from A to B and from B to A at the same time | All finish, with no deadlock |
| 10,000 random transfers between 20 accounts, 50 clients | Zero sum, no negative balance, and each entry continues the previous balance |
| 50 copies of one request at the same time | One transaction, 50 equal answers |
| The same key with two different bodies at the same time | One wins, the other receives 422 |
| Connection killed between the entries and the commit | Nothing saved, and the same key works again |
| Dispatcher killed after delivering and before marking | Two deliveries, one notification |

- Tests never use a superuser to run the code under test, because it would ignore the grants.
- The tests of ordering and locking also run against a version without the protection, kept only in the test project. It pauses at the critical point, so that it fails every time and not by chance. If it passes, the test proves nothing.
- The code does not retry a deadlock. It would hide the mistake that the tests look for.
- Tests use the PostgreSQL of Docker Compose, with the same image and role script of the local system. Each group of tests creates its own database ([ADR 0002](adr/0002-dotnet-modular-monolith.md)).
