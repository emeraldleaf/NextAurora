# Context Propagation: CorrelationId, UserId, and SessionId

## The Problem It Solves

Imagine a user places an order. That single action kicks off a chain of work across five different services:

```
Storefront → OrderService → PaymentService → ShippingService → NotificationService
```

Each service writes its own log files. When something goes wrong in PaymentService, you have a pile of log lines from every service — but no way to know which ones belong to *that specific user's* failed order. You'd be sifting through thousands of unrelated entries.

Context propagation solves this by stamping **every log line** in every service with three identifiers that travel with the request through the entire chain:

| Field | What It Is | Example |
|-------|-----------|---------|
| `CorrelationId` | A unique ID for the whole transaction | `a1b2c3d4e5f6` |
| `UserId` | The authenticated user's ID | `user-987` |
| `SessionId` | The browser/app session | `sess-abc123` |

With these in your logs, you can search for `CorrelationId = "a1b2c3d4e5f6"` and see exactly what every service did for that one transaction — nothing more, nothing less.

---

## What a Log Line Looks Like

Without context propagation:
```
INFO  Processing payment for order abc
ERROR Payment gateway timeout
```

With context propagation:
```json
{
  "timestamp": "2026-03-06T03:00:00.000Z",
  "level": "ERROR",
  "CorrelationId": "a1b2c3d4e5f6",
  "UserId": "user-987",
  "SessionId": "sess-abc123",
  "message": "Payment gateway timeout"
}
```

Now you can instantly find every log line for this user's transaction, across all services, in the right order.

---

## How the Three IDs Get Their Values

```
Browser / App Client
      │
      │  HTTP Request
      │  Headers:
      │    X-Correlation-Id: a1b2c3d4e5f6   (client sends, or server generates one)
      │    X-Session-Id:     sess-abc123     (client generates once per session)
      │    Authorization:    Bearer <JWT>    (contains the user's ID)
      │
      ▼
   API Gateway / Service HTTP Endpoint
      │
      │  CorrelationIdMiddleware runs here
      │  - Reads X-Correlation-Id (generates one if missing)
      │  - Reads UserId from JWT claim
      │  - Reads SessionId from X-Session-Id header
      │  - Stores all three in Activity baggage
      │
      ▼
   Wolverine Handler (via ContextPropagationMiddleware)
      │
      │  ContextPropagationMiddleware reads envelope headers,
      │  sets baggage, opens logger scope
      │  → Every log line in the handler now carries all three IDs
      │
      ▼
   OutgoingContextMiddleware (outgoing Wolverine envelope)
      │
      │  Reads baggage, writes onto envelope headers
      │  (RabbitMQ message headers on the wire):
      │    X-User-Id, X-Session-Id — each only when present.
      │  Correlation is NOT a custom header: it rides
      │  Wolverine's envelope CorrelationId / W3C traceparent
      │
      ▼
   Next Service's Wolverine Handler (incoming async message)
         │
         │  ContextPropagationMiddleware reads envelope headers
         │  back into Activity baggage
         │  Opens logger scope — same three IDs continue
         │
         ▼
      And so on...
```

---

## The Moving Parts

### 1. `CorrelationIdMiddleware` — The Entry Point for HTTP

**File:** `NextAurora.ServiceDefaults/Middleware/CorrelationIdMiddleware.cs`

This runs on every incoming HTTP request, after authentication (it needs the user) and before authorization. It:

1. Looks for `X-Correlation-Id` in the request headers. If it isn't there, or has characters that don't fit into a response header, generates a new ID from the trace.
2. Reads the `sub` claim from the JWT bearer token (the authenticated user's ID).
3. Reads `X-Session-Id` from the request headers.
4. Stores all three in **Activity baggage** — think of this as a thread-local backpack that travels with the request.
5. Opens a `logger.BeginScope()` so every log line within this request automatically includes all three fields.
6. Echoes `X-Correlation-Id` back in the response header so the client can use it for support requests. An error response has it too, unless the error comes before this middleware, for instance while the token is checked.
7. Keeps the three fields in `HttpContext.Items` for `GlobalExceptionHandler`. That one runs after this scope has ended, and opens it again for the line that reports the error.

```csharp
// Simplified view of what it does
var correlationId = request.Headers["X-Correlation-Id"] ?? GenerateNew();
var userId        = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;   // from JWT
var sessionId     = request.Headers["X-Session-Id"].FirstOrDefault();

Activity.Current?.SetBaggage("correlation.id", correlationId);
if (userId    is not null) Activity.Current?.SetBaggage("user.id",     userId);
if (sessionId is not null) Activity.Current?.SetBaggage("session.id",  sessionId);
```

> **Note:** `UserId` is only present when the user is authenticated. Anonymous requests will have `CorrelationId` and possibly `SessionId`, but not `UserId`. This is intentional — never crash because a field is absent.

---

### 2. `ContextPropagationMiddleware` — Enriches Every Handler Log Line

**File:** `NextAurora.ServiceDefaults/Messaging/ContextPropagationMiddleware.cs`

Wolverine's middleware pipeline lets you run cross-cutting code around every command and query handler. `ContextPropagationMiddleware` sits in that pipeline and:

1. Reads the three IDs from `Envelope.Headers` (`X-Correlation-Id` falls back to Wolverine's built-in `envelope.CorrelationId`, then the current trace ID).
2. Restores them into `Activity.Current` baggage.
3. Opens a `logger.BeginScope()` — the three IDs plus `MessageId` — for the duration of the handler.

Because of the `BeginScope`, **every single log line** produced anywhere inside the handler — including lines from repositories, domain services, or anything else called transitively — automatically carries `CorrelationId`, `UserId`, and `SessionId` without those classes needing to know about them.

```
Request arrives
    └── ContextPropagationMiddleware (opens scope with CorrelationId/UserId/SessionId)
            └── FluentValidation (validates the command)  ← logs here carry the IDs
                    └── YourHandler.HandleAsync()         ← and here
                            └── context.SaveChangesAsync()  ← and here too
```

---

### 3. `OutgoingContextMiddleware` — Carries Context to the Next Service

**File:** `NextAurora.ServiceDefaults/Messaging/ContextPropagationMiddleware.cs` (same file as `ContextPropagationMiddleware`).

When a service publishes an event, context would normally be lost — the message is fire-and-forget. `OutgoingContextMiddleware` runs on every outgoing Wolverine envelope and reads `user.id` and `session.id` from `Activity.Current` baggage, writing them onto `Envelope.Headers` when present. `CorrelationId` is deliberately **not** stamped here — Wolverine already carries it on the envelope via W3C trace-context propagation, and the receiving `ContextPropagationMiddleware` reads it as its fallback:

```csharp
// Conceptual view — the middleware writes onto Envelope.Headers, which
// Wolverine maps to the underlying transport (RabbitMQ message headers
// today; each transport maps the envelope headers to its native equivalent).
if (userId    is not null) envelope.Headers["X-User-Id"]    = userId;
if (sessionId is not null) envelope.Headers["X-Session-Id"] = sessionId;
```

`WolverineEventPublisher` itself is just a thin wrapper around `IMessageBus.PublishAsync` — it doesn't extract or stamp context. Domain code can stay infrastructure-agnostic; the middleware does the work.

The headers ride along with the message and are available to the receiving service.

---

### 4. Wolverine Message Handlers — The Entry Point for Async Messages

Wolverine discovers and invokes handler methods (`Handle(TEvent e)`) automatically for every incoming RabbitMQ message. `ContextPropagationMiddleware` runs before each handler, mirroring what `CorrelationIdMiddleware` does for HTTP — it reads the three IDs from `Envelope.Headers`, restores them into Activity baggage, and opens a logger scope.

```csharp
// Conceptual view of what ContextPropagationMiddleware.Before() does.
// You never write this code in handlers — the middleware does it once for everyone.
var correlationId = envelope.Headers["X-Correlation-Id"]
                   ?? envelope.CorrelationId?.ToString()
                   ?? Activity.Current?.TraceId.ToString();
var userId    = envelope.Headers["X-User-Id"];
var sessionId = envelope.Headers["X-Session-Id"];

if (correlationId is not null) Activity.Current?.SetBaggage("correlation.id", correlationId);
if (userId        is not null) Activity.Current?.SetBaggage("user.id",        userId);
if (sessionId     is not null) Activity.Current?.SetBaggage("session.id",     sessionId);

_scope = logger.BeginScope(/* dict with non-null IDs */);
```

All three IDs are then available in Activity baggage and the logger scope for the duration of the handler chain — no per-handler boilerplate.

---

## The Baggage / Scope Key Names

These names are the contract. Use them exactly — casing matters.

| Concept | Activity Baggage Key | Message Property | Logger Scope Key |
|---------|---------------------|-----------------|-----------------|
| Correlation ID | `correlation.id` | `X-Correlation-Id` | `CorrelationId` |
| User ID | `user.id` | `X-User-Id` | `UserId` |
| Session ID | `session.id` | `X-Session-Id` | `SessionId` |

**Baggage keys** use dots (lowercase) — this matches the OpenTelemetry W3C baggage standard.  
**Message/HTTP property names** use `X-` prefix with title case — standard HTTP header convention.  
**Logger scope keys** use PascalCase — this is what appears in your structured log output (Seq, Application Insights, etc.).

---

## Adding Context Propagation to a New Service

If you add a fifth or sixth service, here is the checklist:

**HTTP entry point:**
- `CorrelationIdMiddleware` runs automatically via `app.MapDefaultEndpoints()` — no extra registration needed per service.

**Wolverine pipeline:**
- Call `opts.AddNextAuroraContextPropagation()` inside `UseWolverine()` — it's in `ServiceDefaults` and registers both `ContextPropagationMiddleware` and `OutgoingContextMiddleware`.

**Outgoing events:**
- Publish via a method-parameter `IMessageContext` inside the handler (see `OrderService/Features/PlaceOrder.cs`) so the envelope enlists in the handler's transaction. `OutgoingContextMiddleware` stamps `X-User-Id`/`X-Session-Id` onto every outgoing envelope automatically.

**Incoming RabbitMQ messages:**
- Wolverine + `ContextPropagationMiddleware` handles context extraction for all async message handlers automatically. No per-handler boilerplate needed.

---

## Searching Logs in Practice

Once deployed with a structured log sink (Seq, Azure Monitor, Application Insights), you can:

**Find everything for one transaction:**
```
CorrelationId = "a1b2c3d4e5f6"
```

**Find all errors for a specific user today:**
```
UserId = "user-987" AND level = "ERROR" AND timestamp > "2026-03-06"
```

**Find all actions in a browser session:**
```
SessionId = "sess-abc123"
```

**Reconstruct the full event chain for a failed order:**
```
CorrelationId = "a1b2c3d4e5f6" | sort by timestamp asc
```

This last query gives you every log line — from the initial HTTP request through every RabbitMQ hop — in chronological order, across all five services.

---

## Common Pitfalls

**Don't null-check aggressively in handlers.** The context is already null-safe at the middleware and processor level. If `UserId` is absent from baggage, it simply won't appear in the log scope — your handler doesn't need to worry about it.

**Don't create a new `CorrelationId` inside a handler.** It should always flow from the entry point. If you generate a new one mid-chain, you'll break the trail and be unable to join log lines across services.

**Don't use `string.Empty` as a fallback.** An empty string will appear as a log field with no value, which is more confusing than the field simply being absent. The null-check pattern (`if (x is not null) scope["Key"] = x`) is deliberate.

**Dictionary requires `StringComparer.Ordinal`.** The Meziantou analyzer (MA0002) enforces this. Always pass the comparer:
```csharp
var scope = new Dictionary<string, object?>(StringComparer.Ordinal);
```

**Activity may be null.** In test environments without a tracing listener, `Activity.Current` can be null. All baggage reads use `?.` to guard against this.
