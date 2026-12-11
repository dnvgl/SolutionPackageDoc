using DNV.Outbox.Cosmos;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

/// <summary>
/// The one Cosmos transactional batch of the current unit of work (scoped). The integration-event
/// handlers enqueue onto it first; OrdersDbContext then stages the order document onto it and
/// executes it. A batch is bound to one partition, so a unit of work changes exactly one order.
/// </summary>
public interface IOrderBatchAccessor
{
	/// <summary>Returns the batch for <paramref name="orderId"/>, creating it on first use.</summary>
	/// <exception cref="InvalidOperationException">A different order already owns this scope's batch.</exception>
	ICosmosOutboxBatch ForOrder(string orderId);
}

public sealed class OrderBatchAccessor(ICosmosOutboxBatchFactory factory) : IOrderBatchAccessor
{
	private string? _orderId;
	private ICosmosOutboxBatch? _batch;

	public ICosmosOutboxBatch ForOrder(string orderId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

		if (_batch is null)
		{
			// The partition key value is the order id: order, outbox records and the sequence
			// counter for "order-{id}" all live in this one logical partition.
			_batch = factory.ForPartition(orderId);
			_orderId = orderId;
			return _batch;
		}

		if (!string.Equals(_orderId, orderId, StringComparison.Ordinal))
		{
			throw new InvalidOperationException(
				$"This unit of work already writes order '{_orderId}'. A Cosmos transactional batch spans one partition, so one unit of work can change only one order (attempted '{orderId}').");
		}

		return _batch;
	}
}
