# 0004: Signed entries in whole cents, one currency

**Status:** Accepted

## Context

Double entry says that money always leaves one account and enters another. The model needs a way to write this that a person can check by hand and a database can verify.

## Decision

**Three tables.** An account has a balance. A transaction says what happened. An entry says how much one account changed in one transaction. A transaction has at least two entries, and each account appears at most once in it. The database requires both.

**One signed amount.** Entries of a transaction add up to zero. Positive means that the wallet owes more to the account, which an accountant calls a credit. Negative is a debit. The balance is the sum.

**Whole cents.** `bigint` in PostgreSQL, `long` in C# and an integer in JSON. The maximum amount and a limit on balances keep every value inside what a JavaScript number represents exactly. Text such as `150.00` exists only on the screen and in the provider file, and one function converts it, without floating point.

**One currency**, the Brazilian real, with no currency column.

**Four kinds of account:**

| Kind | How many | Meaning | Can be negative |
|---|---|---|---|
| Customer | One per customer | What the wallet owes to them | No |
| Settlement | One | Mirror of the money held by the provider | Yes, and normally is |
| Fees | One | Cost charged by the provider | Yes, and normally is |
| Suspense | One | Amounts that nobody has explained yet | Yes |

**Two dates.** `created_at` is when the transaction was saved, filled by the database. `business_date` is the day it belongs to, in America/Sao_Paulo, filled by the application with a clock read after the accounts are locked ([why](0009-reconciliation.md#closing-a-day)). They fall on different days in two cases: adjustments, which belong to the day of the statement that they explain, and the history created by the seed.

**Identifiers.** Accounts and transactions use UUID version 7, created by PostgreSQL. Entries use a sequence, which gives the order of the statement ([why it is safe](0005-balance-and-locking.md)).

## Alternatives

- **Debit and credit columns with positive amounts:** the vocabulary of accountants, but every sum needs a condition, and it is possible to fill both or none.
- **Debit as positive:** common in accounting systems. Customer balances would be negative, and every screen would have to change the sign.
- **One row per transfer, with source and destination:** simpler for transfers, but has no place for a transaction with three accounts, and the balance of an account needs two sums.
- **`numeric` amounts:** exact in PostgreSQL and C#, but not in JavaScript, and would accept half a cent.
- **Currency column from the start:** looks like preparation, but the zero sum would have to be per currency, and exchange needs its own accounts. Adding it later is a migration with a default value.

## Consequences

- The sum of all accounts is always zero, so one query checks the whole ledger.
- The settlement account shows a negative number, which needs one sentence of explanation in the operator view.
- Every deposit and withdrawal touches the same settlement account. See the cost in [ADR 0005](0005-balance-and-locking.md).
