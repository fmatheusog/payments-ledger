# 0007: Idempotency key in the same transaction as the money

**Status:** Accepted

## Context

A customer confirms a transfer and the connection drops. Did the money move? The page cannot know, so it has to be able to send the same request again without moving the money twice.

The hard cases are two copies at the same time, the same key with different content, and a process that dies in the middle.

## Decision

Every request that moves money requires the header `Idempotency-Key`. The server saves the key in the same database transaction as the money:

1. Begin, and insert the actor, the key and a fingerprint of the request with `ON CONFLICT DO NOTHING`.
2. If the key was inserted, run the operation, save the status and body of the answer in the same row, and commit.
3. If it already existed, compare the fingerprint and return the saved answer.

| Situation | Answer |
|---|---|
| No key, or longer than 64 characters | 400 |
| Repeated, same content | The original status and body, with `Idempotency-Replayed: true` |
| Repeated, different content | 422 `idempotency_key_reused` |
| First request still running | Waits up to 2 seconds for its result, then 409 `request_in_progress` with `Retry-After` |
| First request failed before the commit | The row does not exist, so the key works as new |

**Request in progress.** There is no "in progress" status to clean. The second insertion waits for the first transaction, because the primary key is the same. If the first commits, the second finds the answer. If it fails, the second takes the key. This was confirmed in PostgreSQL 18, including the time limit for waiting. The limit is part of the same change that creates the keys.

**Scope.** The key belongs to who sent it: a customer or the operator. Two customers can use the same key, and nobody can discover the answer of another.

**Fingerprint.** SHA-256 of the route and of the values already validated. Spaces or the order of the fields do not matter.

**What is stored.** Any answer decided after taking the key, including refusals. Repeating a transfer refused for lack of funds gives the same refusal, even if the balance has changed. A new attempt is a new intention and uses a new key. Invalid requests (400) and unexpected errors (500) are not stored.

**Expiration.** Keys do not expire. A late repetition after the expiration would move money again, and the cost of keeping them is one small row per operation, in a system that never deletes its entries.

**In the page.** The key is created when the customer reviews the transfer, and changes if any field changes. Before sending, the page saves the key and the request in the `sessionStorage` of the tab, and removes them only after a final answer. So a reload after a lost answer does not create a new key: the page finds the unfinished transfer, says so, and repeats it with the same one. It does this only for the customer who started it. If tab storage cannot save the review, the page stops before posting. The mounted view makes at most one automatic retry after an unconfirmed transport response or a valid wait hint and then offers a manual retry. It honors the server delay while the page remains open. A reload makes one recovery attempt with the saved key after validating the customer again and can receive a fresh wait hint. If the receipt differs from the review or the server reports a reused key, the page saves a stop marker for that intent and shows the reason after reload. A replay preserves the original receipt, and the page reads the current balance separately.

## Alternatives

- **Key in a cache such as Redis:** the key and the money would be in different systems, and one could be saved without the other.
- **Save the key first, in its own transaction:** allows an immediate answer for requests in progress, but a process that dies leaves the key locked, and someone has to decide when to release it.
- **Detect equal transfers in a short period:** needs no key, but two equal transfers can be intentional.
- **Delete after 24 hours:** common in public APIs with a large volume. It is the option if the table ever becomes a problem; the first step would be to delete only the saved body.
- **Save only the identifier of the transaction and build the answer again:** less space, but the second answer could differ from the first after a change in the code.

## Consequences

- A repeated request holds a connection while it waits, for up to 2 seconds. The limit of requests in progress also covers this.
- The saved answers keep their old format after a change in the API.
- This protects against repetition by the client. It does not stop someone from confirming the same transfer twice on purpose.
- Closing the tab loses the saved key. The statement is then the way to know whether the money moved.

## References

- [The Idempotency-Key HTTP header field](https://datatracker.ietf.org/doc/draft-ietf-httpapi-idempotency-key-header/), an Internet-Draft. The codes 400, 409 and 422 follow it.
