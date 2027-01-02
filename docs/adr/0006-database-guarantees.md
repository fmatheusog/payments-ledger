# 0006: The database enforces zero sum and immutability

**Status:** Accepted

## Context

The C# code builds balanced transactions. But code changes, and a maintenance script or a new module may not use the same method. A ledger should refuse wrong money no matter who writes it.

A `CHECK` constraint sees one row. Zero sum is about several rows, which are inserted one after the other, so it can only be checked at the end.

## Decision

Five functions, and nothing else, live in the database:

| Function | When it runs | What it does |
|---|---|---|
| `lock_accounts` | Called by the modules | Locks accounts in order and returns their balances |
| `fill_balance` | Before each entry is inserted | Locks the account and writes the balance after the entry, without changing the account |
| `apply_entry` | After each entry is inserted | Adds the amount to the account, and fails if the result is not the balance written in the entry |
| `check_transaction` | At commit, for each new transaction and entry | Refuses if the sum is not zero or if the number of entries is not the declared one |
| `refuse_change` | Before `UPDATE`, `DELETE` or `TRUNCATE` on transactions and entries | Always refuses |

**Zero sum.** `check_transaction` is a constraint trigger, `DEFERRABLE INITIALLY DEFERRED`, so PostgreSQL runs it when the transaction commits. It is on both tables. Only on entries, it would not notice a transaction without any.

**A closed transaction.** The transaction row declares how many entries it has, and a `CHECK` requires at least two. Without the declared number, a balanced pair could be added later to an old transaction: the sum would still be zero, and history would have changed. Without the minimum, a transaction that declares zero entries would be accepted.

**Why two triggers for the balance.** The first idea was one trigger, before the insertion, that changed the account and filled the entry. PostgreSQL runs that kind of trigger before it resolves `ON CONFLICT`. So `INSERT ... ON CONFLICT DO NOTHING` with a repeated entry changed the balance and inserted nothing. A trigger that runs after the insertion only sees rows that exist.

**Permissions of the application role**, by schema and column:

| Table | Can |
|---|---|
| `ledger.accounts` | Read |
| `ledger.transactions` | Read, and insert everything except the identifier and `created_at` |
| `ledger.entries` | Read, and insert only the transaction, the account and the amount |
| `ledger.outbox` | Read, insert, and update only the columns about delivery |
| `ledger.checks` | Read and insert |
| `wallet.customers` | Read |
| `wallet.notifications` | Read and insert |
| `reconciliation.statements`, `statement_lines`, `pairs` | Read and insert |
| `reconciliation.differences` | Read, insert, and update only the columns about the resolution |
| `api.idempotency_keys` | Read, insert, and update only the answer |

It has no `DELETE` or `TRUNCATE` anywhere. Deleting a key, for example, would allow a second payment. The permission to run functions is removed from everybody, and the role receives only `lock_accounts`.

The first three functions of the table run with the rights of the owner and a fixed `search_path`. The owner creates the accounts and the customers. Money, including the one of the seed, is always posted with the application role.

**Owner.** The owner could have changed the tables, so `refuse_change` also stops them. It is a protection against accidents: the owner can disable a trigger, but has to do it on purpose.

## Alternatives

- **Only in the code, with good tests:** simpler to debug, but the guarantee ends where the code ends.
- **Everything in one `post_transaction` function:** the application would have no permission to insert, so there would be fewer paths to protect. It moves the whole logic to PL/pgSQL, where it is harder to test, to type and to return good errors. The triggers refuse the same wrong states and leave the flow in C#.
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

The refusals above were tried in a temporary PostgreSQL 18 container before writing this record, and so was the mistake of the single trigger. The project turns each one into a test, including the `ON CONFLICT` statement.

## References

- [`CREATE TRIGGER`, constraint triggers](https://www.postgresql.org/docs/18/sql-createtrigger.html)
- [`SET CONSTRAINTS`](https://www.postgresql.org/docs/18/sql-set-constraints.html)
