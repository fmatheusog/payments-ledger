# 0015: Deposits and withdrawals are confirmed and referenced by the API

**Status:** Accepted

## Context

Money enters and leaves through a fictional provider that confirms at once. Reconciliation needs the [reference of the provider](0009-reconciliation.md#pairing) on each operation, but there is no provider to call. The request only has to say how much.

## Decision

**Reference.** The Wallet creates it, as `PRV-` followed by 32 hexadecimal digits of a random UUID, and saves it with the transaction. The client never sends it, and the unique constraint of the ledger refuses a repetition. A replayed request returns the stored receipt, so it does not create a second reference.

**Description.** It is fixed: `Deposit` or `Withdrawal`. The customer writes nothing, so the body is only `amountCents`.

**Admission.** Transfers, deposits and withdrawals share one limit of requests in progress, with the settings `Transfers:*` and the code `transfer_queue_full`, because they share one pool of connections.

## Alternatives

- **A sequence such as `PRV-000412`:** easier to read, but needs a migration and a new permission for a number that only has to be unique.
- **The client sends the reference:** a customer could take the reference of another operation, and the provider is the one who gives it.
- **A second admission limit:** two limits would have to add up to less than the pool, and one more setting would have to be explained.

## Consequences

- Provider statement files that should pair with operations made in the wallet have to copy these references.
- Every deposit and withdrawal waits for the settlement account, as [ADR 0005](0005-balance-and-locking.md) describes, and holds one of the shared permits while it waits.
