# Sample 11 — Ordered delivery across transactions (Cosmos DB + EF Core + HTTP)

Two users change the same order at the same time, each in their own transaction. Every change
commits the order document **and** its integration events in one Cosmos transactional batch, and
the events of all those transactions reach the consumer **in commit order**, delivered by two
competing dispatcher nodes over plain HTTP.

---

## 1. What this demonstrates

Ordering inside one transaction is easy: the events are written together. The hard case is
ordering **across** transactions on the same aggregate:

| Who   | Does                                    | Events                                    |
| ----- | --------------------------------------- | ----------------------------------------- |
| alice | places the order                        | `OrderPlaced`                             |
| alice | adds two lines (one transaction)        | `OrderLineAdded` ×2                       |
| bob   | sets the shipping address               | `ShippingAddressSet`                      |
| alice | issues the invoice                      | `InvoiceIssued`, `OrderConfirmed`         |
| bob   | adds a delivery note                    | `DeliveryNoteAdded`                       |
| alice | ships the order                         | `OrderShipped`                            |

alice's and bob's changes run concurrently, so bob's address can commit before, between or after
alice's changes. Every one of those interleavings is valid. What is **not** valid:

- a consumer seeing `OrderShipped` before `ShippingAddressSet`, which would make it ship to no address;
- `OrderConfirmed` before `InvoiceIssued`;
- the events of one transaction interleaved with another's.

With two dispatcher nodes, each polling the same outbox, naive delivery breaks all of these. This
sample uses `OutboxSequence.ForKey("order-{id}")`, so every order's events form one sequence
numbered in commit order, and a dispatcher only claims the **head** of a sequence: the lowest
number not yet delivered. First deliveries therefore arrive in sequence. Delivery is still
at-least-once, so a redelivered copy of an earlier number can arrive late (section 7).

Also shown:

- **The SolutionPackage unit of work over EF Core and Cosmos.** `OrdersDbContext` is the
  `IUoWProvider`. Domain events are published through MediatR and turned into outbox records, and
  `SaveChangesAsync` commits the order and the records in **one** transactional batch.
- **Optimistic concurrency.** Concurrent commits on one order conflict on the order's ETag or on
  the sequence counter. The Producer retries the whole unit of work and reports how often it did.
- **Domain rules close the race.** Lines only while `Placed`; address and notes only before
  `Shipped`. A change that loses the race gets HTTP 409 and never reaches the outbox. The consumer
  treats an address or note *after* `OrderShipped` as an ordering violation, proving the end-to-end
  guarantee.

```text
                 alice ──┐   ┌── bob
                         ▼   ▼
                  ┌────────────────┐  one batch per unit of work:
                  │    Producer    │  order document + outbox records + sequence counter
                  │ EF Core + UoW  │
                  └───────┬────────┘
                          ▼
          ┌──────────────────────────────────┐
          │ Cosmos DB  sales11 / orders      │  partition key /orderId:
          │  Order │ outbox records │ counter│  all three live in the order's partition
          └───────┬──────────────────┬───────┘
                  ▼                  ▼
          ┌────────────┐      ┌────────────┐
          │ Dispatcher │      │ Dispatcher │   claim leases; one head per sequence
          │   node-a   │      │   node-b   │
          └─────┬──────┘      └──────┬─────┘
                └──────── HTTP ──────┘
                          ▼
                  ┌────────────────┐
                  │    Consumer    │  checks x-outbox-sequence-number per ordering key
                  └────────────────┘
```

## 2. Prerequisites

- .NET 10 SDK and PowerShell 7.4 or later. `verify.ps1` runs on Windows only: it uses
  `Get-CimInstance Win32_Process` and `Get-NetTCPConnection`.
- The **Azure Cosmos DB Emulator**, running. Nothing else: no Azure subscription, no Service Bus.

The key in `appsettings.json` is the emulator's **well-known, public** key. It is identical on
every machine and grants access only to the local emulator. It is not a secret.

## 3. Cost

None. Everything runs locally against the emulator.

## 4. Setup

Start the emulator from an **elevated** PowerShell window:

```powershell
& 'C:\Program Files\Azure Cosmos DB Emulator\Microsoft.Azure.Cosmos.Emulator.exe' /NoExplorer /PartitionCount=10
```

`/PartitionCount=10` and `/DisableRateLimiting` are optional. `/PartitionCount=10`, as in sample
06, caps the emulator at 10 partitioned containers instead of 25, which keeps its footprint small;
this sample needs one. The Producer creates database `sales11` and container `orders`
(partition key `/orderId`) at startup, with `Cosmos:ProvisionedThroughput` RU/s: 400 by default,
raised to 10000 by `verify.ps1` for its concurrent run. The value must be at least 400 and a
multiple of 100, or the Producer refuses to start. It is applied only when the container is
created: an existing container keeps its throughput until the Producer recreates it with
`Cosmos__ResetDatabase=true`. The dispatchers never provision.

Ordered delivery needs the Cosmos account's consistency to be **Session or stronger**. The
emulator's default is Session, and none of the sample's Cosmos clients overrides it. Under `Eventual` or
`ConsistentPrefix` the dispatcher logs error 3301 and claims no sequenced records.
EF Core reads through its own `CosmosClient`, separate from the SDK client that writes the batch, so on
a real account under Session consistency an EF read can lag the latest write; that only causes extra
ETag retries.

## 5. Run

All commands below run from the `samples\Outbox` folder. From inside
`11-OrderedDelivery-CosmosEf-Http`, drop the `.\11-OrderedDelivery-CosmosEf-Http` prefix: for
example `pwsh -File .\verify.ps1` and `dotnet run --project .\Consumer`.

### The fast way

```powershell
pwsh -File .\11-OrderedDelivery-CosmosEf-Http\verify.ps1
```

It needs PowerShell 7.4 or later, and it fails fast if a process of this sample is already running
or port 5011 or 5012 is taken. It starts the Consumer, the Producer (with a database reset and
10000 RU/s), and two dispatcher nodes. It places 10 orders, runs alice's and bob's changes
concurrently on all of them, and ships them. It then asserts that every order arrived complete and
in order (8 events in 6 transactions, no violations), that both nodes delivered, that each order
reads back through EF Core with the values it sent, and that the Producer counted 60 commits.

### By hand

```powershell
# Terminal 1 — the consumer
dotnet run --project .\11-OrderedDelivery-CosmosEf-Http\Consumer
# Terminal 2 — the producer; ResetDatabase gives a clean start
$env:Cosmos__ResetDatabase='true'; dotnet run --project .\11-OrderedDelivery-CosmosEf-Http\Producer
# Terminals 3 and 4 — two dispatcher nodes
dotnet run --project .\11-OrderedDelivery-CosmosEf-Http\Dispatcher --launch-profile node-a
dotnet run --project .\11-OrderedDelivery-CosmosEf-Http\Dispatcher --launch-profile node-b
```

`$env:Cosmos__ResetDatabase` stays set in terminal 2, so every later Producer start there deletes
the database again. Remove it with `Remove-Item Env:Cosmos__ResetDatabase` once you want to keep
the data.

Then walk through `sample.http` from top to bottom, and finish with `GET {{consumer}}/results`.

## 6. What you should see

### verify.ps1

```text
Orders:            10, each 8 events in 6 transactions, in order
Events received:   80 (0 duplicate(s) ignored)
Per node:          node-a=49, node-b=31
Producer commits:  60; conflict retries: etag=12, sequence=0 across 10 order(s)
Example sequence:  1:OrderPlaced(alice) > 2:OrderLineAdded(alice) > 3:OrderLineAdded(alice) > 4:InvoiceIssued(alice) > 5:OrderConfirmed(alice) > 6:ShippingAddressSet(bob) > 7:DeliveryNoteAdded(bob) > 8:OrderShipped(alice)

PASS
```

### One order at the consumer

`GET /results` lists each order under `orders[]`. Its `sequence` array holds the accepted events
as `seq:EventType(user)`. One possible interleaving, with bob's address landing between alice's
lines and her invoice, joined with ` > ` the way `verify.ps1` prints it:

```text
1:OrderPlaced(alice) > 2:OrderLineAdded(alice) > 3:OrderLineAdded(alice) > 4:ShippingAddressSet(bob)
  > 5:InvoiceIssued(alice) > 6:OrderConfirmed(alice) > 7:DeliveryNoteAdded(bob) > 8:OrderShipped(alice)
```

That order has `eventCount: 8` and `transactionCount: 6`, and the top-level `violationCount` is 0.
Walking `sample.http` in order gives exactly this sequence. In `verify.ps1`, where alice and bob
run concurrently, the positions of bob's two events vary from order to order; the checks still
pass.

### The dispatcher nodes

Each node logs what it sends. A single order's events may be sent by both nodes. The first send of
each number follows the sequence. If a claim expires while a send is still in flight, the other node
can resend that number and move on; the original, slower send can then arrive late, and the consumer
counts it as a duplicate:

```text
[node-a] Sending order-3f2c... seq 4 ShippingAddressSet (attempt 1)
[node-b] Sending order-3f2c... seq 5 InvoiceIssued (attempt 1)
```

### The late change

After `ship`, bob's delivery note gets `409 {"error":"rule", ...}`. The rejected unit of work
wrote nothing, so no event is ever enqueued.

## 7. How it works

### One container, one partition, one batch

Cosmos is atomic only inside a transactional batch: **one container and one logical partition**.
So the order, its outbox records and its sequence counter all live in container `orders` under
partition key `/orderId`. The outbox library writes the `orderId` property onto its own documents,
so they land in the order's partition.

### The unit of work

Each request runs one unit of work in a fresh DI scope:

1. The repository loads the order through EF Core (a point read, tracked).
2. The domain method changes it and raises domain events.
3. `UnitOfWork.SaveAllEntitiesAsync` publishes those events through MediatR.
   `OrderIntegrationEventHandler` maps each one to an integration event and enqueues it on the
   order's `ICosmosOutboxBatch` with `partitionKey: orderId` and `OutboxSequence.ForKey("order-{id}")`.
4. It then calls `OrdersDbContext.SaveChangesAsync`, which **does not call EF's own save**: EF 10's
   Cosmos provider writes one document at a time. Instead it stages the tracked order as a
   `CreateItem` or an ETag-guarded `ReplaceItem` on the **same** batch, and executes it. Order,
   outbox records and counter commit together or not at all.

A transactional batch holds at most 100 operations: the order, the counter and one outbox record
per event. So one `lines` request accepts at most 98 lines (`OrderEndpoints.MaxLinesPerRequest`);
a larger one gets HTTP 400 before any unit of work runs.

### The conflict retry

Two concurrent units of work on one order both read the same ETag and counter. The first commit
wins. The second fails:

- on the order's ETag (a plain `OutboxTransactionException`, which `OrdersDbContext` classifies by
  re-reading the order: an ETag that has moved on means a lost race); or
- on the sequence counter (`OutboxSequenceConflictException`).

`OrdersDbContext` maps both to `OrderConcurrencyException`, and `OrderUnitOfWorkRunner` retries the
whole unit of work in a new scope, up to 5 times, with a short random delay. On retry the domain
rules are re-evaluated against the fresh order, which is why a too-late change becomes a clean 409.
`GET /stats` counts the commits and the conflicts: `commits`, `etagConflicts`, `sequenceConflicts`
and `ordersWithRetries`.

When the retries run out, the request gets `409 {"error":"concurrency","kind":"etag"}` (or
`"sequence"`). A create that finds an order with the same id already there gets `"kind":"exists"`
and is not retried; with server-generated ids that does not happen in practice.

A batch failure that is not a lost race is not retried, and the request returns HTTP 500. That
covers a re-read that finds the order gone (404) or its ETag unchanged, which rethrows the batch
failure, and a re-read that itself fails with any other status (for example 429 or 503), which
throws an `InvalidOperationException` with the batch failure as its inner exception. Usually
nothing was written, but a timeout or 503 during the batch is ambiguous: the batch may have
committed. Check `GET /orders/{id}` before retrying.

### Ordering comes from the outbox, not the transport

HTTP has no ordering. The outbox provides it:

- **At commit**, the counter document assigns each event the next number in its ordering key.
  Because the counter is in the batch, numbers follow commit order and have no gaps.
- **At dispatch**, a record is only claimable when it is the lowest undelivered number in its
  sequence. A failed delivery blocks its successors (head-of-line) instead of being overtaken.
- **On the wire**, the HTTP destination sends, among others, `x-outbox-ordering-key`,
  `x-outbox-sequence-group` and `x-outbox-sequence-number`, alongside `x-outbox-id`, `x-event-id`,
  `x-event-type`, `x-outbox-attempt` and, when a trace is active, `traceparent`. The ordering key is
  percent-encoded (`Uri.EscapeDataString`); the consumer decodes it with `Uri.UnescapeDataString`.

Head-of-line blocking has a cost. A record that keeps failing gets up to 8 attempts by default.
Only timeouts, network errors and the statuses 408, 423, 425, 429, 500, 502, 503 and 504 are
retried; any other status dead-letters the record at once. Once it is dead-lettered, **every later
event of that `order-{id}` key is blocked**, and the dispatcher logs warning 3008, until an
operator calls `IOutboxStore.RequeueAsync` (retry it) or `IOutboxStore.SkipAsync` (give up on it).
A skip leaves a real gap, which this consumer then reports as a `Gap` violation. See
[Blocking, Requeue and Skip](../../../../SolutionPackage/src/Outbox/README.md#blocking-requeue-and-skip)
in the library README.

The consumer checks each order's events by `x-outbox-sequence-number`:

| Arrival | Outcome |
| --- | --- |
| `seq == last + 1` | Accepted. A `ShippingAddressSet` or `DeliveryNoteAdded` after `OrderShipped` is also recorded as a `ChangeAfterShipment` violation. |
| `seq > last + 1` | Accepted and recorded as a `Gap` violation. |
| A seq already received, with the same `x-event-id` | A duplicate: an at-least-once redelivery, such as a late copy sent before its claim expired. Counted and ignored. |
| A seq already received, with a different `x-event-id` | Counted as a duplicate and recorded as a `SequenceCollision` violation. |
| An unseen seq at or below `last` | Inserted in seq order and recorded as an `OutOfOrder` violation. |

A body that is not valid JSON is logged, and the event is recorded without its body fields. Once an
order has shipped, `GET /results` also checks its whole sequence: `OrderPlaced` first,
`OrderShipped` last, `OrderConfirmed` right after `InvoiceIssued`, no line after the invoice, a
`ShippingAddressSet` present (a delivery note is optional), and each transaction's events
contiguous.

Every sequenced event gets HTTP 204, even a duplicate or a violation. An error status would not
help: the dispatcher would retry the record and then dead-letter it (at once for a status such as
400), which blocks the rest of the order's sequence and hides the problem from `GET /results`.
Only a request without the ordering headers gets HTTP 400; every event in this sample carries them.

See [Ordered delivery](../../../../SolutionPackage/src/Outbox/README.md#ordered-delivery) in the
library README for the full rules, including the duplicate rule in its *Consumers* section.

### EF Core 11

EF Core 11 adds transactional batches to the Cosmos provider (`AutoTransactionBehavior`). Once it
can include the outbox's documents in the same batch, it can replace the custom
`SaveChangesAsync` override. The rest of the sample stays the same.

### Azure Service Bus instead of HTTP

The design is destination-agnostic. With `AddServiceBusDestination` and
`UseSequenceAsSessionId = true`, each order's events go to one Service Bus session, and a session
receiver processes them in order. Sample 09 shows the Service Bus setup.

## 8. Troubleshooting

| Symptom | Cause and fix |
| --- | --- |
| `Cannot reach a Cosmos account` | The emulator is not running. Start it elevated (section 4). |
| Producer `/health` returns 503 for a long time | The emulator is still starting, or `ResetDatabase` is recreating the database. Wait. |
| `409 {"error":"concurrency"}` | `kind` tells why. `etag` or `sequence`: five retries were not enough under heavy contention; retry the call. `exists`: an order with that id already exists. |
| HTTP 500 on a write | The batch failed for a reason other than a lost race, or the re-read that classifies it failed (often 429 under rate limiting). The Producer log has the cause. Usually nothing was written, but after a timeout or 503 during the batch it may have committed: check `GET /orders/{id}` before retrying the call. For heavy load start the emulator with `/DisableRateLimiting` or raise `Cosmos:ProvisionedThroughput` (section 4). |
| `400 {"error":"validation"}` on `lines` | No lines, or more than 98 lines in one request. Split the lines over several requests. |
| Producer exits with "ProvisionedThroughput must be at least 400 RU/s" | `Cosmos:ProvisionedThroughput` is below 400 or not a multiple of 100. |
| Nothing arrives at the consumer | `Outbox:ConsumerEndpoint` in the Dispatcher's settings does not point at the Consumer's `/events` (default `http://localhost:5012/events`). Or the Consumer was down long enough for a record to use up its 8 attempts (about two minutes of backoff) and be dead-lettered; a wrong path dead-letters on the first 404. The dispatcher then logs warning 3008 and the whole order waits. Requeue the dead letter with `IOutboxStore.RequeueAsync`, or start clean with `Cosmos__ResetDatabase=true`. |
| "No discriminators matched" | EF's `Order` query is no longer filtered by `docType`, so it tries to materialize the outbox and counter documents that share the partition. That happens when `IsComplete(false)` (or the whole `HasDiscriminator<string>("docType")` line) is removed from `OrdersDbContext`. Restore it. With the filter in place, a document without `docType: "Order"` is simply not returned; order documents get it from `OrderDocumentMapper`. |
| `verify.ps1`: "Processes of this sample are already running" | A Producer, Consumer or Dispatcher from an earlier run is still alive. Stop it by PID (`Stop-Process -Id <PID>`) and re-run. |
| Port 5011 or 5012 in use | A previous run is still alive. Stop it by PID, or pass `-ProducerPort` / `-ConsumerPort` to `verify.ps1`. |

## 9. Teardown

Stop the processes with Ctrl+C. To remove the data, restart the Producer with
`Cosmos__ResetDatabase=true`, or delete database `sales11` in the emulator's Data Explorer.
