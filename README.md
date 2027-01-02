# Payments Ledger

**English** | [Português](README.pt-BR.md)

A digital wallet built on a double-entry ledger, focused on consistency, idempotency and auditability.

[Explore the recorded demo](https://fmatheusog.github.io/payments-ledger/) · Run the wallet with `docker compose up --build --wait`.

> **Status:** the local wallet supports fictional sessions, balances, account statements and retry-safe transfers. The public demo explores the concurrency run. Reconciliation is planned.

## Explore the concurrency run

The demo is read-only and uses fictional accounts. One controlled run of the real API and PostgreSQL observed 200 requests waiting together across ten accounts. It recorded 160 postings, 10 replays, 10 conflicting keys and 20 insufficient-funds refusals. The 320 journal entries sum to zero. Inspect the actual replies, filter by account or outcome, and play through the entries in journal order.

The page links to the capture's source commit and verification tests. CI validates the committed file and captures a new run to check the same invariants. The local wallet opens the same explorer through **Explore the recorded run**. For the format and ordering decisions, see the [recording ADR](docs/adr/0011-recorded-tour.md).

## Run the wallet locally

From a clean checkout with Docker and the Compose and Buildx plugins:

```sh
docker compose up --build --wait
```

Open [the wallet](http://127.0.0.1:4231), choose a fictional customer, and transfer money to another customer. Compose starts PostgreSQL, runs migrations and opening deposits, then waits for the API to read the customer directory. `docker compose down` stops the services and preserves the database volume. Sign in again after an API restart.

The wallet and database bind to loopback. Set `LEDGER_APP_PORT` and `LEDGER_DB_PORT` to choose different host ports. The built app runs as a non-root user with a read-only filesystem and receives only the application database password.

### Read the statement

Every line shows the date, the other side, the description, the amount and the balance after it. **Show older entries** reads the next 20 with a cursor, so a transfer that arrives meanwhile does not repeat or hide a line. Opening a line shows your own entry, never the balance of the other side. See [the ordering decision](docs/adr/0014-wallet-statement-order.md).

### Recover a transfer

A dropped connection can hide a transfer that already posted. The wallet keeps the reviewed request and its key in the current tab. If the same customer reloads and still has a saved transfer, the wallet can retry with that key and recover the original receipt. If the outcome stays uncertain, **Retry transfer** uses the same request. A replay shows the original receipt and reads the current balance separately. Closing the tab can discard the saved request. See [the idempotency decision](docs/adr/0007-idempotency-keys.md).

## Develop locally

Install the .NET 11 SDK, Node 26 and pnpm. Start the API with `dotnet run --project src/Api`.
In another terminal, run `pnpm --dir web install --frozen-lockfile` and `pnpm --dir web dev`.
Open [the development web app](http://127.0.0.1:4230). The dev server uses the API on port 4231. To try transfers in this mode, start, migrate and seed the database as described below.

Run the Chromium wallet checks from the repo root with `node tests/wallet-browser.mjs` after installing web dependencies and Chromium with `pnpm --dir web exec playwright install chromium`. The runner starts and removes its own Compose project.

### Local database

Run `docker compose up db --wait` to start PostgreSQL on loopback port 4232. Set the development passwords in the shell without printing them. On Bash:

```sh
LEDGER_ADMIN_PASSWORD="$(docker compose exec -T db printenv POSTGRES_PASSWORD)"
LEDGER_OWNER_PASSWORD="$(docker compose exec -T db printenv LEDGER_OWNER_PASSWORD)"
LEDGER_APP_PASSWORD="$(docker compose exec -T db printenv LEDGER_APP_PASSWORD)"
export LEDGER_ADMIN_PASSWORD LEDGER_OWNER_PASSWORD LEDGER_APP_PASSWORD
```

On PowerShell:

```powershell
$env:LEDGER_ADMIN_PASSWORD = docker compose exec -T db printenv POSTGRES_PASSWORD
$env:LEDGER_OWNER_PASSWORD = docker compose exec -T db printenv LEDGER_OWNER_PASSWORD
$env:LEDGER_APP_PASSWORD = docker compose exec -T db printenv LEDGER_APP_PASSWORD
```

Run `dotnet run --project src/Database -- migrate` to apply the SQL files and `dotnet test --project tests/Integration` to test the real roles in an isolated database copy. Only the tests use the administrator password to create and remove their databases.

Run `dotnet run --project src/Database -- seed` to create eight fictional customers and post their opening deposits. Repeating the command leaves their balances and transaction history intact.

Run `dotnet run --project src/Database -- verify` to recalculate balances and check the ledger in a read-only snapshot. Verification needs only the application password and returns exit code 1 when any check fails.

## Problem

Money has to move between accounts without a cent being lost, duplicated or left unexplained, even when requests are retried, arrive at the same time or fail halfway.

## Principles

1. **The database refuses wrong money.** Every transaction adds up to zero, and history cannot be edited. Triggers, constraints and permissions enforce it, not only the code ([how](docs/adr/0006-database-guarantees.md)).
2. **Simultaneous transfers never overdraw.** Accounts are locked before the balance is read, always in the same order, so there are no deadlocks either ([how](docs/adr/0005-balance-and-locking.md)).
3. **Repeating a request never moves money twice.** The key of the request and the money are saved together, or not at all ([how](docs/adr/0007-idempotency-keys.md)).
4. **Every difference is explained.** The ledger is compared with the statement of a fictional provider, and corrections are new transactions ([how](docs/adr/0009-reconciliation.md)).
5. **A guarantee needs proof.** Scripted tests remove the locks and must fail with a known error, such as a deadlock ([how](docs/architecture.md#testing-strategy)).
6. **Zero cost by design.** GitHub Pages serves the recording of a real run. The wallet runs locally with one command.

## Documentation

- [Requirements](docs/requirements.md)
- [Architecture](docs/architecture.md)
- [Decision records](docs/adr/README.md)

## Planned architecture

```mermaid
flowchart LR
    U[Customer or operator] --> W[Web app]
    W --> A[API]
    A --> WA[Wallet]
    A --> R[Reconciliation]
    WA --> L[Ledger]
    R --> L
    L --> D[(PostgreSQL)]
    D -->|events| N[Notifications]
```

One process, one database, and modules separated by the compiler ([why](docs/adr/0002-dotnet-modular-monolith.md)).

## Planned scope

- **Front end:** balance, statement, transfers, reconciliation view, and a recorded run of simultaneous transfers to explore
- **Back end:** double-entry ledger, idempotent API, concurrency control, reliable events, reconciliation
- **Infrastructure:** containers, CI with a real PostgreSQL, Ansible playbook and restore drill tested in CI

**Out of scope:** real money, real payment providers and regulatory compliance. All data will be fictional.

**Known limits:** there is no password, so anyone can enter as any fictional customer. A daily backup can lose up to one day, which would not be acceptable for real money.

## Stack

| Area | Choice |
|---|---|
| Front end | React, TypeScript, Tailwind CSS |
| Back end | C#, .NET 11, ASP.NET Core, Dapper |
| Database | PostgreSQL 18 |
| Tests | xUnit, Vitest, Playwright |
| Infrastructure | Docker Compose, GitHub Actions, GitHub Pages for the demo, Ansible playbook tested in CI against a container (no server is running) |

## Roadmap

- [x] **Planning:** requirements, architecture and first decision records
- [x] **Foundation:** repository structure, CI, database and the guarantees of the ledger
- [x] **First transfer:** from the screen to the database, started with one command
- [x] **Concurrency and idempotency:** repeated requests, simultaneous transfers and failures in the middle
- [x] **Public demo:** a recorded run of simultaneous transfers, to explore on GitHub Pages
- [ ] **Wallet:** statement (done), deposits, withdrawals and notifications
- [ ] **Reconciliation:** statement import, differences and their resolution
- [ ] **Hardening:** performance, security and accessibility
- [ ] **Release:** restore drill, Ansible playbook tested in CI, recorded tour in the demo
