namespace Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

/// <summary>The commit lost a race with another unit of work on the same order.</summary>
public sealed class OrderConcurrencyException(string kind, string orderId, Exception innerException)
	: Exception($"Order '{orderId}' commit conflict ({kind}). Nothing was written.", innerException)
{
	/// <summary>Another transaction advanced the "order-{id}" sequence counter first.</summary>
	public const string Sequence = "sequence";

	/// <summary>Another transaction replaced the order document first (stale ETag).</summary>
	public const string ETag = "etag";

	/// <summary>An order with this id already exists. Not retryable.</summary>
	public const string Exists = "exists";

	public string Kind { get; } = kind;

	public string OrderId { get; } = orderId;

	/// <summary>Re-running the whole unit of work on fresh state can succeed.</summary>
	public bool IsRetryable => Kind is Sequence or ETag;
}

public sealed class OrderNotFoundException(string orderId) : Exception($"Order '{orderId}' was not found.")
{
	public string OrderId { get; } = orderId;
}
