# 0006: The database enforces zero sum and immutability

**Status:** Proposed

## Context

The C# code builds balanced transactions. But code changes, and a maintenance script or a new module may not use the same method. A ledger should refuse wrong money no matter who writes it.

A `CHECK` constraint sees one row. Zero sum is about several rows, which are inserted one after the other, so it can only be checked at the end.

## Decision

Four functions, and nothing else, live in the database:

| Function | When it runs | What it does |
|---|---|---|
| `lock_accounts` | Called by the Ledger | Locks accounts in order and returns their balances |
| `apply_entry` | Before each entry is inserted | Adds the amount to the account and writes the resulting balance in the entry |
| `check_transaction` | At commit, for each new transaction and entry | Refuses if the sum is not zero or if the number of entries is not the declared one |
| `refuse_change` | Before `UPDATE`, `DELETE` or `TRUNCATE` on transactions and entries | Always refuses |

**Zero sum.** `check_transaction` is a constraint trigger, `DEFERRABLE INITIALLY DEFERRED`, so PostgreSQL runs it when the transaction commits. It is on both tables. Only on entries, it would not notice a transaction without any.

**A closed transaction.** The transaction row declares how many entries it has. Without this, a balanced pair could be added later to an old transaction: the sum would still be zero, and history would have changed.

**Permissions of the application role:**

| Table | Can |
|---|---|
| `accounts` | Read. It has no permission to change a balance |
| `transactions`, `entries` | Read and insert |
| `outbox` | Read, insert, and update only the columns about delivery |

`lock_accounts` and `apply_entry` run with the rights of the owner and a fixed `search_path`. New accounts are created only by the seed, which runs as the owner.

**Owner.** The owner could have changed the tables, so `refuse_change` also stops them. It is a protection against accidents: the owner can disable a trigger, but has to do it on purpose.

## Alternatives

- **Only in the code, with good tests:** simpler to debug, but the guarantee ends where the code ends.
- **Everything in one `post_transaction` function:** the strongest option, because the application would have no permission to insert. It moves the whole logic to PL/pgSQL, where it is harder to test, to type and to return good errors. The deferred check gives the same guarantee and leaves the flow in C#.
- **Application updates the balance and a trigger verifies:** checking needs the sum of the account, which grows with it.
- **Chain of hashes between entries:** would reveal changes made by a superuser. It is useful when the auditor does not trust who runs the database, but here it is the same person.
- **Immutability only by grants:** enough against the application, but a wrong command in a maintenance session would erase history.

## Consequences

- Someone who reads only the C# code does not see the balance being updated. The Ledger has a comment that leads here.
- The check runs once per inserted row, so three times in a transfer. Each one reads two entries by index.
- An error at commit has no friendly message. This is right: it never comes from a request, only from a mistake in the code.
- Restoring a backup does not run the triggers again, because `pg_restore` creates them after loading the rows. The drill confirms it ([ADR 0012](0012-backup-and-restore.md)).
- The owner can still write a wrong balance directly in an account. The check of the ledger finds it, because the entries no longer match.
- Superusers are outside every guarantee. The running system never receives that password.

All the refusals above were tried in a temporary PostgreSQL 18 container before writing this record. The project turns each one into a test.

## References

- [`CREATE TRIGGER`, constraint triggers](https://www.postgresql.org/docs/18/sql-createtrigger.html)
- [`SET CONSTRAINTS`](https://www.postgresql.org/docs/18/sql-set-constraints.html)
