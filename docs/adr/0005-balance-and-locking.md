# 0005: Stored balance, and accounts locked in a fixed order

**Status:** Proposed

## Context

Two questions depend on each other: where does the balance come from, and how do two simultaneous transfers not spend it twice?

Reading a balance, comparing and then writing is the classic mistake. Two requests read 100.00, both approve 80.00, and the account ends at -60.00.

## Decision

**Stored balance.** Each account row has its balance. Each entry also has the balance after it. The entries remain the truth: a check recalculates everything from them.

**Row locks, always in the same order.** Inside a transaction at the default isolation level, Read Committed:

1. Lock all the accounts involved with one statement, in order of identifier.
2. Read the balances, which now nobody else can change, and the clock.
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
- Each lock waits at most 2 seconds, and a whole statement at most 5. Both limits are settings, so that a test with hundreds of requests can use higher values. The import of a statement and the check of the ledger read much more, and have a limit of their own.
- The code never retries a deadlock: it would be a mistake in the order, and has to be seen.

## Alternatives

**For the balance:**

| Option | In favor | Against |
|---|---|---|
| Sum of the entries | Nothing can diverge | Slower as the account grows, and preventing overdraft still needs a lock |
| Snapshots plus recent entries | Reading stays fast with little duplication | A job to create snapshots, two sources in each query, and the same lock |
| **Stored balance** | Reading one row, and the row is the natural thing to lock | Can diverge, so the database has to keep it and a check has to verify it |

**For the settlement account**, which every deposit and withdrawal touches:

| Option | In favor | Against |
|---|---|---|
| No stored balance, because it has no overdraft rule | Deposits and withdrawals of different customers do not wait for each other | Its entries have no balance after them, its balance needs a sum, and the import of a statement loses the lock that closes the day ([ADR 0009](0009-reconciliation.md#closing-a-day)) |
| Several accounts, one chosen per operation | Less waiting, same rules | More accounts to lock and add up in reconciliation |
| **One account like the others** | One rule for every account | A single line of deposits and withdrawals |

**For simultaneous transfers:**

| Option | In favor | Against |
|---|---|---|
| One conditional update, `SET balance = balance - x WHERE balance >= x` | One statement, no previous read | With two accounts, the order of the updates still matters. Inserting entries before the lock gives them numbers in the wrong order |
| Optimistic, with a version number | No waiting when there is no conflict | On a busy account almost every attempt fails and repeats, and someone may never succeed |
| Serializable isolation | The database finds any conflict, including ones nobody thought of | Every transaction must be ready to repeat, and the error appears in places that are hard to predict |
| **Row locks in order** | Requests wait in line, no repetition, easy to explain | Every writer must follow the order, and one busy account limits the speed |

Serializable would be the better choice if the rules involved many rows, such as a limit for the total of several accounts. Here each rule is about a row that is already locked.

## What the lock prevents

The trigger updates the balance in one atomic step, and the `CHECK` refuses a negative one. So even without the lock no account would go below zero. The lock prevents three other things. Each one was reproduced in a temporary PostgreSQL 18 container, with two connections that stop at the critical point:

| Two connections, without locking first | What happened | With the lock |
|---|---|---|
| A sends to B while B sends to A | One of them fails with a deadlock, SQLSTATE `40P01` | Both finish |
| Two transfers of 80.00 from an account with 100.00 | Both read 100.00. The second fails in the constraint, SQLSTATE `23514`, which the customer would see as an internal error | The second reads 20.00 and is refused with `insufficient_funds` |
| One entry takes its number, waits, and another with a higher number is applied before | The final balance is right, but the statement shows balances in an impossible order | The order of the numbers is the order of the facts |

The third case is the less obvious one. Locking first makes the order of the entries of an account equal to the order in which they happened.

These three schedules become the tests that run without the lock and must fail as described.

## Consequences

- Transfers between different accounts do not wait for each other. Transfers on the same account happen one at a time.
- Every deposit and withdrawal locks the settlement account, so they form a single line. This is the known limit of the design. Dividing that account in several will only be considered if a measurement asks for it.
- A network call while the locks are held would stop the line, so there is none inside the transaction.
- The project will measure row locks, optimistic version and serializable with the same load and publish the numbers in `docs/performance.md`. If they contradict this record, a new one replaces it.

## References

- [Explicit locking](https://www.postgresql.org/docs/18/explicit-locking.html)
- [Transaction isolation](https://www.postgresql.org/docs/18/transaction-iso.html)
- [Locking clause of `SELECT`](https://www.postgresql.org/docs/18/sql-select.html#SQL-FOR-UPDATE-SHARE)
