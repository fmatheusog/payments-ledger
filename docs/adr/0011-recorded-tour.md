# 0011: The demo is a recorded tour

**Status:** Proposed

## Context

The public demo has no API and no database ([ADR 0001](0001-zero-cost-local-and-static-demo.md)). It still has to show transfers, refusals, repeated requests, reconciliation and, above all, many simultaneous transfers.

Writing the rules of the ledger again in TypeScript would create a second ledger, with its own mistakes, pretending to be the first.

## Decision

The demo is a sequence of steps recorded from the real system. The browser shows; it never decides or calculates.

**Tour.** A script runs against the real API, with a new database. At each step it saves the request, the response and the responses that the screens need after it. The visitor goes forward and back, with the same pages of the local system. The steps are:

1. See a balance and a statement.
2. Send a transfer.
3. Lose the answer and repeat the request with the same key.
4. Use the same key with another amount, and be refused.
5. Try to send more than the balance.
6. As the operator, import a statement and resolve its differences.
7. Replay the simultaneous transfers.

**Simultaneous transfers.** A command sends 200 requests at the same time to the real API, between 10 accounts, including repeated and conflicting ones. It records when each request started and ended, its answer, and every entry with the balance after it. The page plays this file in the order of the entries, with controls for pause and speed. That order agrees with the history of every account, because accounts are locked before entries receive their numbers ([ADR 0005](0005-balance-and-locking.md)).

**One client, two implementations.** The web app talks to an interface. One implementation calls the API, and the other reads the files. The replay is the same page in both.

**Honesty.** A permanent notice says that the demo is recorded, with the date and the commit. Fields are filled and cannot be edited, so nobody believes that a typed amount was processed.

**In CI.** The tour is recorded again and compared with the committed files, after replacing identifiers and times by fixed values. The simultaneous run is never equal twice, so CI checks the committed file instead: same format, zero sum, no negative balance and each entry continuing the previous one. It also makes a new run, which must pass the same checks.

## Alternatives

- **Rules rewritten in TypeScript:** a free and interactive demo of something that is not the project.
- **PostgreSQL compiled to run in the browser:** the triggers would be real, but there is a single connection, so no concurrency, and the C# code would still be missing.
- **Recorded combinations of accounts and amounts:** looks freer, but the number of files grows quickly and every gap looks like a defect.
- **A video:** simple, but not accessible, heavy and never checked by CI.

## Consequences

- The visitor cannot try an amount of their own. The notice points to the local command.
- A change in a response requires recording the tour again in the same pull request.
- The replay shows one run that worked. The proof is in the tests, and the page links to them.
