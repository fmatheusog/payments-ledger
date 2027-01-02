# 0008: Transactional outbox without a broker

**Status:** Proposed

## Context

Other parts of the system need to know that money moved. In the first version, the customer who receives a transfer gets a notification.

Notifying after the commit can lose the event if the process dies between the two. Notifying before can announce a transfer that did not happen.

## Decision

**Write.** Posting a transaction also inserts one event in `ledger.outbox`, in the same database transaction. The event exists if, and only if, the money moved.

**Deliver.** A background service in the same process takes the oldest event that is due with `FOR NO KEY UPDATE SKIP LOCKED`, calls the consumer and marks the event as delivered. It continues until there is none, and then looks again every second.

**Consume.** The consumer writes in its own database transaction, as if it were another system. The primary key of a notification is the event and the customer, so inserting it a second time does nothing. There is no foreign key to the event, because an external system would not have one.

**Repeat.** A failure increases the number of attempts and schedules the next one, from one second up to one hour. Events are never abandoned. The operator view shows how many are waiting and the age of the oldest one.

The guarantee is **at least once**. If the process dies after the consumer saves and before the event is marked, it is delivered again. A test causes exactly this.

## Alternatives

- **A broker, such as RabbitMQ or Kafka:** right when there are several systems. It does not remove the outbox, because the database and the broker still do not share a transaction. Here it would be one more container for one consumer.
- **Notification written in the same transaction as the transfer:** simpler, and enough for this consumer. It would not show how to deliver to something outside the database, and every new consumer would make the transfer slower and more fragile.
- **`LISTEN` and `NOTIFY`:** faster than looking every second, but messages are lost if nobody is connected, so the table would still be needed.
- **Reading the PostgreSQL log (change data capture):** no extra table to write, but much more to operate.

## Consequences

- A notification can take a little more than a second to appear.
- The order of delivery is not guaranteed after a failure. Consumers must not depend on it.
- The separation is partly artificial, because the consumer uses the same database. Replacing it with a real external system changes the consumer and not the Ledger.
- The type of lock matters. With `FOR UPDATE`, a consumer that referred to the event with a foreign key would wait for the dispatcher, which waits for the consumer. This was reproduced in PostgreSQL 18. The weaker lock avoids it even if a future consumer has that key.
- The seed marks its own events as delivered. Without this, the first start would deliver 90 days of notifications.
- Delivered events stay in the table. An index only on the pending ones keeps the search fast.
