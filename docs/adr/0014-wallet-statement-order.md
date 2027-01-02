# 0014: Account statements follow journal order

**Status:** Accepted

## Context

A customer needs to explain their balance from a statement and open the transaction behind each line. The ledger records a business date and a balance after each entry. For the same account, locks are acquired before entry IDs are allocated and held until commit. The identity sequence uses its default cache of one, so each account's committed IDs follow that order. Gaps and interleaving by other accounts are expected. A statement can span several HTTP requests while other sessions post transfers. [Issue #19](https://github.com/fmatheusog/payments-ledger/issues/19) · [ADR 0005](0005-balance-and-locking.md)

## Decision

`GET /api/v1/account/entries` returns at most 20 entries for the customer account in the active session, most recent entry ID first. The caller can pass the returned `nextCursor` string as `cursor` to get the next page. A null cursor means the statement has no older page. An absent request cursor starts from the latest entry. A blank, repeated, out-of-range, or malformed cursor returns `400 invalid_cursor`.

The cursor represents the last delivered entry ID as ASCII digits in the positive signed 64-bit range. A sign, whitespace, and other characters are invalid. The browser sends the string back unchanged, so pagination can represent the full range of PostgreSQL identity values. The database always filters by the session's account and uses `own.id < @Before` as a parameterized bound on later pages. The first page omits the bound. A cursor gives no authority to look up another account.

A B-tree index on `(account_id, id DESC)` supports the account filter and an ordered, bounded scan. The query asks for one extra row to detect another page and derives the cursor from the last delivered row. A new committed entry for the same account has a higher ID and appears when the customer refreshes from the first page. Older pages continue from their existing cursor without a long-running transaction.

Each item includes the transaction UUID, the business date, the description, the signed cents and the stored balance after that entry. The projection includes the other customer's name for a two-party transfer and uses null when no single customer counterparty exists. For deposits and withdrawals, the app labels the fictional provider from the operation kind. The browser formats the values the API returns. Opening a row uses the existing customer projection at `GET /api/v1/transactions/{id}`. Both reads scope data to the session account, return no other account's identifier or balance, and use `Cache-Control: no-store`. The browser supplies the active customer's `Expected-Actor` on every page and detail request. It discards the previous actor's rows and cursor when the session changes and recovers the session after `409 session_changed`. [ADR 0010](0010-session-without-password.md)

## Alternatives

- **Offset pagination.** New entries move the offsets of older rows, causing repeats or omissions between requests.
- **Order by business date or response time.** Several entries can share the same date. Journal sequence preserves the exact order used by the stored balances.
- **Read the live balance and calculate previous balances.** The database already stores the authoritative history, including intermediate balances and the entries needed to explain them.

## Consequences

- A new index increases ledger write work and disk usage. The owner migration builds it inside the existing per-script transaction. Schedule upgrades while API writers are stopped because index creation blocks writes to the table.
- Customers refresh the first page to see new entries. Existing pages continue backward through their previously selected range.
- The API tests must post another transfer between pages and check for repeats, omissions and balance discontinuities. They must also check that a different account's cursor cannot expose its entries. Browser coverage must verify that switching sessions during pagination discards the old account's cursor and rows.
