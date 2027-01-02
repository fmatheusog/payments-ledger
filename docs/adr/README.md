# Architecture decision records

Each record explains one decision: the context, the choice, the alternatives and what the choice costs.

A record starts as **Proposed** and becomes **Accepted** once reviewed. Accepted records are not rewritten; a new record replaces the old one.

| Number | Decision | Status |
|---|---|---|
| [0001](0001-zero-cost-local-and-static-demo.md) | Zero cost, local system and static demo | Accepted |
| [0002](0002-dotnet-modular-monolith.md) | .NET 11 and a modular monolith | Accepted |
| [0003](0003-data-access-and-migrations.md) | SQL with Dapper, and migrations in SQL files | Accepted |
| [0004](0004-ledger-model.md) | Signed entries in whole cents, one currency | Accepted |
| [0005](0005-balance-and-locking.md) | Stored balance, and accounts locked in a fixed order | Accepted |
| [0006](0006-database-guarantees.md) | The database enforces zero sum and immutability | Accepted |
| [0007](0007-idempotency-keys.md) | Idempotency key in the same transaction as the money | Accepted |
| [0008](0008-transactional-outbox.md) | Transactional outbox without a broker | Accepted |
| [0009](0009-reconciliation.md) | Reconciliation by reference, resolved by new transactions | Accepted |
| [0010](0010-session-without-password.md) | Real permissions, simulated login | Accepted |
| [0011](0011-recorded-tour.md) | The demo is a recorded run to explore and a recorded tour | Accepted |
| [0012](0012-backup-and-restore.md) | Logical backup, with a restore drill in CI | Accepted |
| [0013](0013-environments-and-secrets.md) | Three environments, and no secret in the repository | Accepted |
| [0014](0014-wallet-statement-order.md) | Account statements follow journal order | Accepted |
| [0015](0015-provider-movements.md) | Deposits and withdrawals are confirmed and referenced by the API | Accepted |
