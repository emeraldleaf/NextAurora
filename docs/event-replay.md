# Event Replay

> **Status: removed and replaced.** The hand-rolled `EventLogs` table and `/admin/events/...` endpoints from earlier versions of this guide were deleted as dead code post-Wolverine. They only ever recorded *replays of replays* — the original events were never logged because the `LoggingEventPublisher` that would have written them was removed during the Wolverine migration.

## What replaced it

[Wolverine's transactional outbox](performance-and-data-correctness.md#resolved-transactional-outbox-via-wolverine) is the canonical answer. Each event-publishing service (Order, Payment, Shipping) has a `wolverine` schema in its own DB containing:

| Table | What it holds |
|---|---|
| `wolverine.wolverine_outgoing_envelopes` | Messages staged in a DB transaction but not yet flushed to the broker. The "in-flight" queue. |
| `wolverine.wolverine_incoming_envelopes` | Inbox: deduplication record for received messages. |
| `wolverine.wolverine_dead_letters` | Messages that exhausted retries and are no longer being processed. |

The schema is auto-created on app startup via `builder.Services.AddResourceSetupOnStartup()`.

## Inspecting state in dev

Aspire spins up the databases as containers, so you can connect with any client. Connection strings appear in the Aspire dashboard's Resources tab.

**PostgreSQL** (Shipping):

```sql
-- Saved, but not sent yet?
SELECT id, message_type, destination, attempts
FROM wolverine.wolverine_outgoing_envelopes
LIMIT 50;

-- Waiting for a retry, or for its turn in a local queue?
SELECT id, message_type, status, attempts, execution_time
FROM wolverine.wolverine_incoming_envelopes
WHERE status <> 'Handled'
LIMIT 50;

-- Given up?
SELECT id, message_type, exception_type, exception_message, sent_at
FROM wolverine.wolverine_dead_letters
ORDER BY sent_at DESC
LIMIT 50;
```

**SQL Server** (Order, Payment) has the same tables and columns. Write `SELECT TOP 50 ...` and leave out the `LIMIT`. Catalog publishes no events and has no such schema.

Rows that stay in `wolverine_outgoing_envelopes` for more than a few seconds usually mean that RabbitMQ can't be reached: look for transport errors in the service's log and in the Aspire dashboard. Rows in `wolverine_dead_letters` are messages that failed on every attempt, so an order stopped there.

## Programmatic access via IMessageStore

For tooling, scripts, and any future operator UI: use Wolverine's `IMessageStore` API rather than querying the schema directly. It's the supported abstraction and survives schema migrations.

```csharp
public class MessageCounts(IMessageStore store)
{
    public async Task<string> ReadAsync()
    {
        var counts = await store.Admin.FetchCountsAsync();
        return $"to send: {counts.Outgoing}, waiting for a retry: {counts.Scheduled}, given up: {counts.DeadLetter}";
    }
}
```

Resending from the DLQ, requeueing scheduled messages, and pausing a sending endpoint are all `IMessageStore` operations. If you need an admin UI later, build it on top of this — don't restore the old `EventLogs` design.

## Related

- [docs/performance-and-data-correctness.md](performance-and-data-correctness.md) — outbox decisions, dual-write problem, retry policies.
- [docs/event-driven-observability.md](event-driven-observability.md) — distributed tracing, event end-to-end.
- [docs/observability.md](observability.md) — metrics (`wolverine-dead-letter-queue`), logs, traces.
- [docs/architecture.md](architecture.md#event-driven-architecture) — event topology and the choreography saga.
