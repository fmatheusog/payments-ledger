# 0005: Stored balance, and accounts locked in a fixed order

**Status:** Proposed

## Context

Two questions depend on each other: where does the balance come from, and how do two simultaneous transfers not spend it twice?

Reading a balance, comparing and then writing is the classic mistake. Two requests read 100.00, both approve 80.00, and the account ends at -60.00.

## Decision

**Stored balance.** Each account row has its balance. Each entry also has the balance after it. The entries remain the truth: a check recalculates everything from them.

**Row locks, always in the same order.** Inside a transaction at the default isolation level, Read Committed:

1. Lock all the accounts involved with one statement, in order of identifier.
2. Read the balances, which now nobody else can change.
3. Refuse, or insert the transaction and its entries.

```sql
SELECT id, kind, balance
FROM ledger.accounts
WHERE id = ANY (ids)
ORDER BY id
FOR NO KEY UPDATE;
```

- After waiting for a lock, PostgreSQL returns the updated row, so the balance read is the current one.
- Two transfers in opposite directions ask for the locks in the same order. One waits for the other, and neither holds what the other needs.
- `FOR NO KEY UPDATE` is the lock that the balance update itself needs. It does not block the foreign key checks of other transactions.
- The statement is inside a function, because a row lock requires permission to update the table, and the application role must not have it ([ADR 0006](0006-database-guarantees.md)).
- A `CHECK` constraint refuses a negative customer balance. If the code above is wrong, the transfer fails instead of overdrawing.
- Locks wait at most 2 seconds. The code never retries a deadlock: it would be a mistake in the order, and has to be seen.

## Alternatives

**For the balance:**

| Option | In favor | Against |
|---|---|---|
| Sum of the entries | Nothing can diverge | Slower as the account grows, and preventing overdraft still needs a lock |
| Snapshots plus recent entries | Reading stays fast with little duplication | A job to create snapshots, two sources in each query, and the same lock |
| **Stored balance** | Reading one row, and the row is the natural thing to lock | Can diverge, so the database has to keep it and a check has to verify it |

**For simultaneous transfers:**

| Option | In favor | Against |
|---|---|---|
| One conditional update, `SET balance = balance - x WHERE balance >= x` | One statement, no previous read | With two accounts, the order of the updates still matters. Inserting entries before the lock gives them numbers in the wrong order |
| Optimistic, with a version number | No waiting when there is no conflict | On a busy account almost every attempt fails and repeats, and someone may never succeed |
| Serializable isolation | The database finds any conflict, including ones nobody thought of | Every transaction must be ready to repeat, and the error appears in places that are hard to predict |
| **Row locks in order** | Requests wait in line, no repetition, easy to explain | Every writer must follow the order, and one busy account limits the speed |

Serializable would be the better choice if the rules involved many rows, such as a limit for the total of several accounts. Here each rule is about a row that is already locked.

## What was tried before writing

A ten-second trial in a temporary PostgreSQL 18 container, with 20 clients and 20 accounts. It is not a benchmark, only a check of the reasoning:

| | Deadlocks | Entries that did not continue the previous balance |
|---|---|---|
| Accounts locked first, in order | 0 | 0 |
| Without the lock, updating from payer to receiver | 2 | 5 |

In the second run each client stopped at its first error, so the real difference is larger.

The last column is the less obvious one. Without the previous lock, a transfer can take a number, wait, and be applied after another with a higher number. The final balance is right, but the statement shows impossible steps. Locking first makes the order of the entries of an account equal to the order in which they happened.

## Consequences

- Transfers between different accounts do not wait for each other. Transfers on the same account happen one at a time.
- Every deposit and withdrawal locks the settlement account, so they form a single line. This is the known limit of the design. The usual solution is to divide that account in several, and it will only be done if a measurement asks for it.
- A network call while the locks are held would stop the line, so there is none inside the transaction.
- The project will measure row locks, optimistic version and serializable with the same load and publish the numbers in `docs/performance.md`. If they contradict this record, a new one replaces it.

## References

- [Explicit locking](https://www.postgresql.org/docs/18/explicit-locking.html)
- [Transaction isolation](https://www.postgresql.org/docs/18/transaction-iso.html)
- [Locking clause of `SELECT`](https://www.postgresql.org/docs/18/sql-select.html#SQL-FOR-UPDATE-SHARE)
