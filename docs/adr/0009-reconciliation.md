# 0009: Reconciliation by reference, resolved by new transactions

**Status:** Proposed

## Context

The ledger says how much money the provider should be holding. The provider has its own version. They differ for ordinary reasons, such as a fee or a withdrawal registered on the next day, and for serious ones. Each cent of difference needs an explanation, and the history cannot be edited to make the numbers match.

## Decision

### Statement

One CSV file per day, from a fictional provider:

```csv
date,reference,kind,amount
2026-12-28,,opening_balance,182400.00
2026-12-28,PRV-000412,deposit,150.00
2026-12-28,PRV-000413,withdrawal,-80.00
2026-12-28,FEE-000077,fee,-2.50
2026-12-28,,closing_balance,182467.50
```

The file is refused as a whole if the format is wrong, if the lines do not lead from the opening to the closing balance, if the day is repeated or has not ended, or if the opening is not the closing of the previous statement. The first statement must open at 0.00, because the ledger also starts at zero.

### Pairing

Deposits and withdrawals of the ledger have the reference given by the provider. Each import looks at the new lines and at everything still open from previous days, up to the date of the statement. It pairs by reference and kind, one line with one operation. There is no attempt to guess by similar amount or date.

What is left is a difference. Its amount is always "provider minus ledger":

| Kind | Meaning | Where the amount can go |
|---|---|---|
| Missing in the ledger | The provider has a line that the ledger does not know | Fees, if it is a fee; otherwise suspense |
| Missing in the statement | The ledger has an operation that the provider did not report | Back to the customer, or suspense |
| Different amount | Same reference, another amount | The customer, or suspense |
| Duplicated by the provider | The reference was already used by another line | Suspense |

### States

A line or an operation is **open**, **paired** or **resolved**. Only open items take part in the next import.

| What the import finds | Result |
|---|---|
| Line and operation with the same amount | They form a pair. If one of them had an open difference, it closes as "arrived later" |
| Line and operation with different amounts | They also form a pair. An open difference of either one closes as "replaced", and a "different amount" opens |
| Line without an operation | A "missing in the ledger" opens, once. Later imports do not open it again |
| Operation without a line | A "missing in the statement" opens, once |
| Line whose reference another line already used | A "duplicated" opens. The line never forms a pair |
| Line of an operation that was already resolved | A "missing in the ledger" opens, because resolved items never return to the pairing |

Example: a deposit of 100.00 is missing on Monday, and a difference of -100.00 opens. On Tuesday the line arrives with 90.00. The first difference closes, and another of -10.00 opens.

### Explanation

After each import, and after each resolution, this must be true:

> closing balance of the last statement − money that the ledger expects at the provider = sum of the open differences

The ledger side is the settlement account with the opposite sign, counting transactions whose business date is up to the day of the statement. If the two sides are not equal, something was not explained, and the operator view says so.

These rules were tried in a small model before writing this record: 24,000 imports of random files, with late lines, other amounts, repeated lines and resolutions. The two sides were always equal. The project repeats this as a test, with the real code and database.

### Resolution

- **It was only late.** A later statement brings the line, and the difference closes by itself, without a transaction.
- **It needs a correction.** The operator chooses the destination and writes the reason. The system posts an adjustment with the amount of the difference: one entry in the settlement account, and the opposite one in the destination. Its business date is the day of the statement where the difference appeared.

The adjustment goes through the same path as a transfer, with an idempotency key and the same guarantees.

### Closing a day

Two things can go wrong at the same time as an import:

- The operator resolves a difference while the import pairs its late line. The same amount would be handled twice.
- A deposit dates itself 23:59:59 and waits for a lock. The import of that day runs just after midnight and does not see it. Then the deposit is saved in a day already closed.

The settlement account orders them. Every deposit, withdrawal, resolution and import locks it with `lock_accounts`, together with the other accounts of the operation, and only then reads the differences and the clock:

- An import that waited sees everything that was saved before it. A resolution that waited sees that the difference is already closed.
- A deposit that waited for the import reads a clock that is already on the next day.

Both problems were reproduced in PostgreSQL 18 without this order, and disappeared with it. The file is read and validated before locking, so the lock covers only the work in the database.

## Alternatives

- **Pairing by amount and date when the reference is missing:** finds more pairs, and some of them are wrong. A wrong pair hides two differences.
- **Correcting the original transaction:** the numbers would match, and nobody would know that they once did not.
- **Resolving fees automatically:** practical in a real company with a fee table. Here the operator decides, so that every adjustment has a person and a reason.
- **A bank standard, such as OFX, CNAB or ISO 20022:** realistic, but most of the work would be reading the format, not explaining differences.

## Consequences

- The files are fictional. Three of them, with planted differences described in one document, come with the project, and the seed stops right before them.
- Deposits made by a visitor in the local system have today's date, so they do not appear in those statements. They do not affect the result either, because of the business date.
- Deposits and withdrawals wait while an import is saved. Transfers between customers do not.
- Undoing a deposit that the customer already spent is refused by the same rule that prevents overdraft. The operator then chooses suspense, which makes the loss visible.
- Taking money out of suspense when the owner is found is left for a later version.
