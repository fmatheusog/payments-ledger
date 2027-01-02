# Requirements

## Context

Payments Ledger is a digital wallet for fictional customers. Customers send money to each other, add money and withdraw it. Behind the screens there is a double-entry ledger: every movement is a transaction with entries that add up to zero.

An operator compares the ledger with the statement of a fictional payment provider, which holds the money outside the wallet, and explains every difference.

It runs in two ways:

| | Local system | Public demo |
|---|---|---|
| How to open it | One Docker Compose command | A link to GitHub Pages |
| What the visitor does | Uses the wallet and the operator view freely | Explores a recorded run of simultaneous transfers and follows a guided tour |
| Answers | From the API and PostgreSQL | Recorded from real runs, with a permanent notice |

## Users

| User | Needs |
|---|---|
| **Customer** | Send money once, even if the connection fails, and understand every line of the statement |
| **Operator** | Know that the ledger is correct, and find, explain and resolve each difference with the provider |
| **Demo visitor** | Understand the project in a few minutes, without installing anything or creating an account |
| **Maintainer** | Know whether a change broke a guarantee about money |

## Main flows

1. **Transfer.** The customer chooses who receives, the amount and a description, reviews and confirms. If the answer does not arrive, the page sends the same request again with the same key, even after a reload.
2. **Statement.** The customer reads the entries of the account, each with the balance after it, and opens one to see who was on the other side.
3. **Reconciliation.** The operator imports the provider statement of a day. The system pairs what it can and lists the differences. The operator resolves each one with a new transaction and a reason.
4. **Proof.** Anyone explores a recorded run of many simultaneous transfers: plays it, follows one account and opens any transfer.

## First version

### Functional requirements

| ID | Requirement |
|---|---|
| F1 | The visitor enters as one of the fictional customers or as the operator, without a password |
| F2 | A customer sees the balance and the statement of their own account, and no other |
| F3 | A customer sends money to another customer |
| F4 | A customer adds and withdraws money through the fictional provider, which confirms at once |
| F5 | Repeating a request with the same key returns the first answer and moves nothing |
| F6 | The customer who receives a transfer gets a notification |
| F7 | The operator lists the transactions, newest first, and opens one to see its entries, who made it and when |
| F8 | The operator imports a provider statement and sees what was paired and what was not |
| F9 | The operator resolves a difference by choosing where the amount goes and writing the reason |
| F10 | The operator runs a check of the whole ledger and sees the result |
| F11 | The visitor replays a recorded run of simultaneous transfers, with repeated and conflicting requests, and filters it by account and outcome |

### Rules of the money

- There is one currency, the Brazilian real. Amounts are whole cents, never fractions or floating point.
- A transfer, deposit or withdrawal is between R$ 0.01 and R$ 1,000,000.00.
- A customer account never goes below zero. There is no credit.
- Each customer has one account. Nobody sends money to themselves.
- A transaction is complete or does not exist. There are no pending transactions.
- Nothing is edited or deleted. A mistake is corrected by a new transaction.
- Dates of the ledger are calendar days in the America/Sao_Paulo time zone.

### Quality requirements

The numbers below are initial targets. They will be measured in real runs, and revised if the measurement shows that they were wrong.

| ID | Area | Target |
|---|---|---|
| Q1 | Zero sum | The database refuses an unbalanced transaction, even when the role of the application writes it with plain SQL |
| Q2 | Overdraft | No customer account below zero in 10,000 random transfers made by 50 simultaneous clients |
| Q3 | Deadlocks | None in the run of Q2, which includes transfers in opposite directions between the same accounts |
| Q4 | Idempotency | 50 simultaneous copies of a request create one transaction and receive the same answer |
| Q5 | Latency of a transfer | Under 100 ms at the 95th percentile, with 20 simultaneous clients on 1,000 accounts |
| Q6 | Latency of reading | Balance and a page of the statement under 50 ms at the 95th percentile, with 1,000,000 entries, 100,000 of them in the account |
| Q7 | Events | None lost when the process is killed; 99% delivered in up to 5 seconds while it runs |
| Q8 | Reconciliation | The difference between the two balances is always equal to the sum of the open differences; a file with 10,000 lines is imported in less than 10 seconds, and deposits wait for less than 2 |
| Q9 | Recovery | A backup restored in an empty database has the same balances and entries and keeps the same protections; the report gives the time it took |
| Q10 | Accessibility | WCAG 2.2 level AA, with automated checks and a manual review of keyboard use, screen reader announcements and 200% zoom |
| Q11 | Cost | No service that can charge for usage |

The throughput of many transfers on a single account is measured and published without a target, because it is the known limit of this design ([ADR 0005](adr/0005-balance-and-locking.md)).

### Situations the first version must handle

| Situation | Expected behavior |
|---|---|
| Balance lower than the amount | Refused with a clear message; nothing moves |
| Answer lost after the money moved | The same key returns the original answer |
| Same key with another amount or receiver | Refused, and the first transfer is not affected |
| Same key while the first request is still running | Waits up to 2 seconds for the first answer, then asks the client to try again |
| Page reloaded after a lost answer | The page finds the unfinished transfer and repeats it with the same key |
| Another tab entered as someone else | The page that is behind is refused and says who is in the session now |
| Process killed in the middle of a transfer | Nothing is saved, and the same key can be used again |
| Statement file with wrong totals, out of sequence or imported twice | Refused as a whole, with the reason |
| Provider line that arrives days later, or with another amount | The open difference closes, and another opens only for what is still not explained |
| Undoing a deposit that the customer already spent | Refused, because the account would go below zero; the operator sends the amount to the suspense account |

## Out of scope

- Real money, real payment providers and regulatory compliance
- Passwords, registration and account recovery ([ADR 0010](adr/0010-session-without-password.md))
- More than one currency, exchange, interest, credit and scheduled transfers
- Deposits that wait for a confirmation, and refunds started by customers
- Moving money from the suspense account to the customer who owns it
- Point-in-time recovery and a second database server ([ADR 0012](adr/0012-backup-and-restore.md))

## Risks

| Risk | Response |
|---|---|
| A concurrency test passes by luck | Scripted tests remove the lock and must fail with the expected error; a random test of the real version reports its seed |
| Rules in triggers surprise whoever reads only the C# code | There are few, each has one job, and the [architecture](architecture.md#who-enforces-what) lists them |
| The demo shows something the system no longer does | CI records the tour again and compares it ([ADR 0011](adr/0011-recorded-tour.md)) |
| The visitor takes the demo for a live system | A permanent notice, and no free form in the demo |
| Someone takes the project for a ready financial product | The README and the requirements state the limits |
| Scope grows | Anything outside the first version becomes an issue, not a change to the current milestone |
