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

The file is refused as a whole if the format is wrong, if the lines do not lead from the opening to the closing balance, if the opening is not the closing of the previous statement, or if the day is repeated or has not ended.

### Pairing

Deposits and withdrawals of the ledger have the reference given by the provider. An import looks at every line and every deposit or withdrawal still without a pair, up to the date of the statement, and pairs those with the same reference and kind. One line, one transaction. There is no attempt to guess by similar amount or date.

What is left is a difference. Its amount is always "provider minus ledger":

| Kind | Meaning | Where the amount can go |
|---|---|---|
| Missing in the ledger | The provider has a line that the ledger does not know | Fees, if it is a fee; otherwise suspense |
| Missing in the statement | The ledger has an operation that the provider did not report | Back to the customer, or suspense |
| Different amount | Same reference, another amount | The customer, or suspense |
| Duplicated by the provider | The same reference appeared again | Suspense |

### Explanation

After each import, and after each resolution, this must be true:

> closing balance of the last statement − money that the ledger expects at the provider = sum of the open differences

The ledger side is the settlement account with the opposite sign, counting transactions whose business date is up to the day of the statement. If the two sides are not equal, something was not explained, and the operator view says so.

### Resolution

- **It was only late.** A later statement brings the line, the pair is formed and the difference closes by itself, without a transaction.
- **It needs a correction.** The operator chooses the destination and writes the reason. The system posts an adjustment with the amount of the difference: one entry in the settlement account, and the opposite one in the destination. Its business date is the day of the statement where the difference appeared.

The adjustment goes through the same path as a transfer, with an idempotency key and the same guarantees. A transaction resolved this way leaves the pairing. If its line appears later, it is a new difference.

## Alternatives

- **Pairing by amount and date when the reference is missing:** finds more pairs, and some of them are wrong. A wrong pair hides two differences.
- **Correcting the original transaction:** the numbers would match, and nobody would know that they once did not.
- **Resolving fees automatically:** practical in a real company with a fee table. Here the operator decides, so that every adjustment has a person and a reason.
- **A bank standard, such as OFX, CNAB or ISO 20022:** realistic, but most of the work would be reading the format, not explaining differences.

## Consequences

- The files are fictional. Three of them, with planted differences described in one document, come with the project, and the seed stops right before them.
- Deposits made by a visitor in the local system have today's date, so they do not appear in those statements. They do not affect the result either, because of the business date.
- Undoing a deposit that the customer already spent is refused by the same rule that prevents overdraft. The operator then chooses suspense, which makes the loss visible.
- Taking money out of suspense when the owner is found is left for a later version.
