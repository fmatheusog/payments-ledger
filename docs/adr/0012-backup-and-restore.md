# 0012: Logical backup, with a restore drill in CI

**Status:** Proposed

## Context

A backup that was never restored is only a hope. In a ledger, restoring has one more question: do the balances, the history and the protections come back the same?

## Decision

**Backup.** `pg_dump` in the custom format. It reads a consistent picture while the system is running and does not block it. On a server, the playbook schedules it once a day and keeps the last seven files, readable only by their owner.

**Restore.** Into an empty database, never over the existing one:

1. Create the roles with the same script as always, because `pg_dump` does not include them.
2. Run `pg_restore`, which stops at the first error.
3. Run the check of the ledger.
4. Point the system to the restored database.

**Drill.** One script does everything and runs in CI on every pull request:

1. Start the system, load the data and make some transfers.
2. Calculate a summary: number of transactions and entries, balance of each account and a hash of the entries in order.
3. Make a backup, and restore it in another PostgreSQL container.
4. Compare the summary and run the check of the ledger.
5. Confirm that the protections came back: the application role cannot edit an entry, an unbalanced transaction is refused, and a new transfer works.
6. Report how long the restore took.

## Alternatives

- **Continuous archiving of the PostgreSQL log, for point-in-time recovery:** loses seconds instead of a day, and is what real money requires. It needs storage outside the server and constant monitoring. Without a server running, it would be configuration that nobody exercises.
- **Copy of the data directory:** fast, but requires stopping the database and the same version.
- **A replica:** protects against the loss of a machine, but not against a wrong command, which is copied at once.

## Consequences

- Up to 24 hours of transactions can be lost. The PostgreSQL documentation itself says that `pg_dump` is not the right choice for regular backups of production, except in simple cases. For real money this would be unacceptable, and the README says so.
- After a restore, reconciliation finds the deposits and withdrawals that were lost, because the provider has them. It does not find lost transfers between customers, which the provider never sees. Nothing in this design recovers those.
- The time measured in CI is for a small database. The report states the size.
- The backup stays on the same machine. Copying it to another place is left to whoever installs the system.

## References

- [`pg_dump`](https://www.postgresql.org/docs/18/app-pgdump.html)
- [Continuous archiving](https://www.postgresql.org/docs/18/continuous-archiving.html)
