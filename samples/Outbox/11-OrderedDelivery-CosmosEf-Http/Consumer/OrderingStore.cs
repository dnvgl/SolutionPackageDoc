using System.Collections.Concurrent;

namespace Outbox.Samples.OrderedCosmosEf.Consumer;

public sealed record ReceivedEvent(
	long Seq,
	string EventType,
	string EventId,
	string OutboxId,
	string? TransactionId,
	string? User,
	int Attempt,
	DateTimeOffset ReceivedAt);

public sealed record Violation(string Kind, string OrderingKey, string? OrderId, long Seq, string EventType, string? User, string Detail);

public enum DeliveryOutcome
{
	Accepted,
	Duplicate,
	Gap,
}

/// <summary>
/// Per-ordering-key state. Deliveries for one key are serialised by a lock on its state;
/// different keys proceed concurrently, as they arrive from both dispatcher nodes.
/// </summary>
public sealed class OrderingStore
{
	private const string Shipped = "OrderShipped";

	private static readonly HashSet<string> FulfilmentChanges = ["ShippingAddressSet", "DeliveryNoteAdded"];

	private readonly ConcurrentDictionary<string, KeyState> _keys = new();
	private readonly ConcurrentQueue<Violation> _violations = new();
	private long _messages;
	private long _duplicates;

	/// <summary>
	/// Records one delivery. At-least-once redelivery carries the same eventId (the outbox keeps the eventId
	/// stable across retries), so an already-seen seq is a duplicate only when its eventId matches too.
	/// </summary>
	public (DeliveryOutcome Outcome, Violation? Violation) Record(string orderingKey, string? orderId, ReceivedEvent received)
	{
		Interlocked.Increment(ref this._messages);
		var state = this._keys.GetOrAdd(orderingKey, _ => new KeyState(orderId));

		lock (state)
		{
			if (received.Seq <= state.LastSeq)
			{
				var existing = state.Events.Find(e => e.Seq == received.Seq);

				if (existing is not null)
				{
					Interlocked.Increment(ref this._duplicates);

					if (existing.EventId == received.EventId)
						return (DeliveryOutcome.Duplicate, null);

					var collision = new Violation("SequenceCollision", orderingKey, orderId, received.Seq, received.EventType, received.User,
						$"Seq {received.Seq} was already delivered as {existing.EventType} ({existing.EventId}).");
					this._violations.Enqueue(collision);
					return (DeliveryOutcome.Duplicate, collision);
				}

				// A late arrival filling an earlier gap: keep it in seq order, but LastSeq does not move back.
				var late = new Violation("OutOfOrder", orderingKey, orderId, received.Seq, received.EventType, received.User,
					$"Seq {received.Seq} arrived after seq {state.LastSeq}.");
				var index = state.Events.FindIndex(e => e.Seq > received.Seq);
				state.Events.Insert(index < 0 ? state.Events.Count : index, received);
				this._violations.Enqueue(late);
				return (DeliveryOutcome.Accepted, late);
			}

			Violation? violation = null;
			var outcome = DeliveryOutcome.Accepted;

			if (received.Seq > state.LastSeq + 1)
			{
				// Head-of-line blocking should make this impossible. Record it and move on: an error response
				// would be retried, then dead-lettered, which blocks the order's sequence and hides the gap.
				outcome = DeliveryOutcome.Gap;
				violation = new Violation("Gap", orderingKey, orderId, received.Seq, received.EventType, received.User,
					$"Expected seq {state.LastSeq + 1}, received {received.Seq}.");
			}
			else if (FulfilmentChanges.Contains(received.EventType) && state.Events.Any(e => e.EventType == Shipped))
			{
				// The Producer's domain rules forbid this; seeing it means ordering broke end to end.
				violation = new Violation("ChangeAfterShipment", orderingKey, orderId, received.Seq, received.EventType, received.User,
					$"{received.EventType} arrived after OrderShipped.");
			}

			state.LastSeq = received.Seq;
			state.Events.Add(received);

			if (violation is not null)
				this._violations.Enqueue(violation);

			return (outcome, violation);
		}
	}

	public void Clear()
	{
		this._keys.Clear();
		this._violations.Clear();
		Interlocked.Exchange(ref this._messages, 0);
		Interlocked.Exchange(ref this._duplicates, 0);
	}

	public object Results()
	{
		var orders = this._keys
			.OrderBy(kv => kv.Key, StringComparer.Ordinal)
			.Select(kv =>
			{
				ReceivedEvent[] events;
				lock (kv.Value)
					events = [.. kv.Value.Events];

				return new
				{
					orderingKey = kv.Key,
					orderId = kv.Value.OrderId,
					eventCount = events.Length,
					transactionCount = events.Select(e => e.TransactionId).Distinct().Count(),
					complete = events.Any(e => e.EventType == Shipped),
					semanticViolations = SemanticChecks(events),
					sequence = events.Select(e => $"{e.Seq}:{e.EventType}({e.User})").ToArray(),
					events,
				};
			})
			.ToArray();

		var semantic = orders.SelectMany(o => o.semanticViolations.Select(v => $"{o.orderingKey}: {v}")).ToArray();

		return new
		{
			messages = Interlocked.Read(ref this._messages),
			duplicates = Interlocked.Read(ref this._duplicates),
			orderCount = orders.Length,
			completeOrders = orders.Count(o => o.complete),
			violationCount = this._violations.Count + semantic.Length,
			violations = this._violations.ToArray(),
			semanticViolations = semantic,
			orders,
		};
	}

	/// <summary>Evaluated only for complete orders: an order still in flight is incomplete, not wrong.</summary>
	private static string[] SemanticChecks(ReceivedEvent[] events)
	{
		if (!events.Any(e => e.EventType == Shipped))
			return [];

		var problems = new List<string>();
		var types = events.Select(e => e.EventType).ToList();

		if (types[0] != "OrderPlaced")
			problems.Add($"First event is {types[0]}, expected OrderPlaced.");

		if (types[^1] != Shipped)
			problems.Add($"Last event is {types[^1]}, expected OrderShipped.");

		var invoice = types.IndexOf("InvoiceIssued");

		if (invoice < 0)
			problems.Add("InvoiceIssued is missing.");
		else
		{
			if (types.LastIndexOf("OrderLineAdded") > invoice)
				problems.Add("OrderLineAdded after InvoiceIssued.");

			if (invoice + 1 >= types.Count || types[invoice + 1] != "OrderConfirmed")
				problems.Add("OrderConfirmed does not immediately follow InvoiceIssued.");
		}

		// Ship requires an address; the delivery note is optional (verify.ps1 asserts the full event count).
		if (!types.Contains("ShippingAddressSet"))
			problems.Add("ShippingAddressSet is missing.");

		// One transaction's events must be contiguous: a transaction id that reappears after another
		// transaction's event means two commits were interleaved inside one sequence range.
		var seen = new HashSet<string?>();
		string? current = null;

		foreach (var e in events)
		{
			if (e.TransactionId == current)
				continue;

			if (!seen.Add(e.TransactionId))
				problems.Add($"Transaction {e.TransactionId} is not contiguous (seq {e.Seq}).");

			current = e.TransactionId;
		}

		return [.. problems];
	}

	private sealed class KeyState(string? orderId)
	{
		public string? OrderId { get; } = orderId;

		public long LastSeq { get; set; }

		public List<ReceivedEvent> Events { get; } = [];
	}
}
