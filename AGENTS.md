# Working in this repository

Instructions for coding agents, and a quick guide for people.

## Commands

Requires the .NET 11 SDK, Node 26, pnpm and Docker.

| Command | What it does |
|---|---|
| `dotnet build` | Build and generate `src/Api/obj/openapi/Debug/Api.json` without opening a database connection; warnings are errors |
| `dotnet format --verify-no-changes` | Check the format; without the option, fix it |
| `dotnet test --project tests/Unit` | Run the tests that need no database |
| `dotnet run --project src/Api` | Start the API on port 4231 |
| `pnpm --dir web install --frozen-lockfile` | Install the locked web dependencies |
| `pnpm --dir web dev` | Start the web app on port 4230; it expects the API on port 4231 |
| `pnpm --dir web check` | Run format, lint, types, tests and build of the web app |
| `pnpm --dir web generate` | Build the API and regenerate the committed TypeScript contract from OpenAPI |
| `docker compose up --build --wait` | Start the wallet, prepare PostgreSQL, and wait for readiness on port 4231 |
| `docker compose up db --wait` | Start PostgreSQL on port 4232 |
| `dotnet run --project src/Database -- migrate` | Apply pending SQL files as `ledger_owner` |
| `dotnet run --project src/Database -- seed` | Create fictional customers and post their opening deposits |
| `dotnet run --project src/Database -- verify` | Recalculate and check the ledger in one read-only snapshot |
| `dotnet run --project tools/Workloads -- record [path]` | Capture a simultaneous transfer run from a clean, committed checkout in a disposable Compose project |
| `dotnet run --project tools/Workloads -- validate-recording [path]` | Check the captured replies and journal without Docker |
| `dotnet test --project tests/Integration` | Run integration tests against a copy of a migrated PostgreSQL database |

Set the database passwords in the shell that runs the .NET commands. See [Local database](README.md#local-database) for commands that read the Compose defaults.

These are planned and do not exist yet. The change that creates each one moves it to the table above.

| Command | What it does |
|---|---|
| `dotnet run --project tools/Workloads -- benchmark` | Measure the latency targets |
| `./infra/drill.sh` | Make a backup, restore it in another container and compare |

Ports are always on 127.0.0.1: 4230 web in development, 4231 API, 4232 database.

The recorder uses separate ports 4227 and 4228. When a path is omitted, it uses
`web/public/recordings/simultaneous-transfers.json`. Use a temporary path to
verify a fresh capture without replacing the file served to visitors.

## Read first

- [Requirements](docs/requirements.md): what the first version does and does not do
- [Architecture](docs/architecture.md): modules, data model, path of a transfer and failure behavior
- [Decision records](docs/adr/README.md): why things are this way

## Rules that must not be broken

1. **Nothing is edited or deleted in the ledger.** A correction is a new transaction.
2. **Every transaction adds up to zero, and the database checks it.** Do not disable a trigger or a constraint, not even in a migration or a test.
3. **Only the Ledger posts money.** Other modules call it with an open transaction.
4. **Lock before reading.** Always with `lock_accounts`, and all the accounts at once. Balances, open differences and the clock are read only after it.
5. **The key, the money, the event and the answer are saved in the same database transaction.**
6. **Nothing slow while accounts are locked.** No network call and no waiting for a person.
7. **Money is whole cents.** `long` in C#, `bigint` in PostgreSQL, integer in JSON. Never `double`, `float` or JavaScript arithmetic.
8. **The account comes from the session.** It is never read from the request. `Expected-Actor` only detects an outdated page.
9. **A deadlock is a defect.** Do not hide it with a retry.
10. **Only fictional data.** No real names, documents, accounts or providers, including in tests.
11. **No service that can charge for usage**, even with a free trial.
12. **No secrets in the repository.** The only exception is the set of local defaults in Docker Compose, which the playbook refuses.

## Boundaries

- `src/Ledger` does not reference other projects, and does not know about HTTP, customers or statements.
- `src/Wallet` and `src/Reconciliation` reference only `src/Ledger`, never each other.
- A module writes only to its own schema. Reading `ledger` tables in a join is allowed.
- `web` talks to the API only through its client interface, which has one implementation for the API and one for the recordings.
- The browser shows values. It does not calculate balances or decide whether something is allowed.

## Standards

- **C#:** nullable enabled, records for data, `async` with `CancellationToken` from the endpoint to the query. Expected results are return values; exceptions are for mistakes and infrastructure.
- **Interfaces** only where a module has to call something it cannot reference. No mediator, generic repository or mapping library.
- **SQL** in raw strings beside the method that uses it, always with parameters and explicit columns.
- **Migrations** are numbered files that only go forward. A merged file is never edited.
- **Time** of the business date comes from `TimeProvider`, so that tests and the seed control it. `created_at` comes from the database.
- **A new dependency** needs a reason in the pull request.

## How to work

- Make one focused change per pull request, up to about 400 lines, linked to an issue.
- A change that contradicts a decision record needs a new record first.
- Money is posted with the role `ledger_app`, also in the seed and in tests. The owner only runs migrations and creates accounts and customers.
- Every kind of lock has a scripted test without it, which must fail with a known error. Do not use a random test for this.
- Do not skip a test, repeat it until it passes or edit an expected result to make a check pass. Report the failure instead.
- Numbers about performance come from a real run, with hardware and commit.
- When a requirement is unclear, choose the simplest option that fits the documents and record the decision in an ADR.

## Writing

- Code, commits and documents are in English.
- `README.md` and `README.pt-BR.md` must be updated together.
- Commits follow Conventional Commits, such as `feat: post transfers`.
- Every relevant file, class, function and component has a comment that says what it does and why it exists. Explain rules and decisions, not the syntax.
