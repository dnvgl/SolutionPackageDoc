using DNV.Domain.Seedwork;
using DNV.Outbox.Abstractions;
using Outbox.Samples.OrderedCosmosEf.Producer.Domain;
using Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Application;

/// <summary>
/// Runs inside UnitOfWork.SaveAllEntitiesAsync, before the DbContext commits. Each domain event is
/// enqueued on the unit of work's Cosmos batch; nothing is written until the batch executes.
/// </summary>
public sealed class OrderIntegrationEventHandler(IOrderBatchAccessor batches, UnitOfWorkContext context) :
	IEventHandler<OrderPlacedDomainEvent>,
	IEventHandler<OrderLineAddedDomainEvent>,
	IEventHandler<InvoiceIssuedDomainEvent>,
	IEventHandler<OrderConfirmedDomainEvent>,
	IEventHandler<ShippingAddressSetDomainEvent>,
	IEventHandler<DeliveryNoteAddedDomainEvent>,
	IEventHandler<OrderShippedDomainEvent>
{
	public Task HandleAsync(OrderPlacedDomainEvent e, CancellationToken cancellationToken = default) =>
		EnqueueAsync(new OrderPlaced
		{
			OrderId = e.OrderId, User = e.User, TransactionId = context.TransactionId, OccurredAt = e.OccurredOn,
			Customer = e.Customer,
		}, cancellationToken);

	public Task HandleAsync(OrderLineAddedDomainEvent e, CancellationToken cancellationToken = default) =>
		EnqueueAsync(new OrderLineAdded
		{
			OrderId = e.OrderId, User = e.User, TransactionId = context.TransactionId, OccurredAt = e.OccurredOn,
			Sku = e.Sku, Qty = e.Qty,
		}, cancellationToken);

	public Task HandleAsync(InvoiceIssuedDomainEvent e, CancellationToken cancellationToken = default) =>
		EnqueueAsync(new InvoiceIssued
		{
			OrderId = e.OrderId, User = e.User, TransactionId = context.TransactionId, OccurredAt = e.OccurredOn,
			Number = e.Number, Amount = e.Amount,
		}, cancellationToken);

	public Task HandleAsync(OrderConfirmedDomainEvent e, CancellationToken cancellationToken = default) =>
		EnqueueAsync(new OrderConfirmed
		{
			OrderId = e.OrderId, User = e.User, TransactionId = context.TransactionId, OccurredAt = e.OccurredOn,
		}, cancellationToken);

	public Task HandleAsync(ShippingAddressSetDomainEvent e, CancellationToken cancellationToken = default) =>
		EnqueueAsync(new ShippingAddressSet
		{
			OrderId = e.OrderId, User = e.User, TransactionId = context.TransactionId, OccurredAt = e.OccurredOn,
			Street = e.Address.Street, City = e.Address.City, PostalCode = e.Address.PostalCode, Country = e.Address.Country,
		}, cancellationToken);

	public Task HandleAsync(DeliveryNoteAddedDomainEvent e, CancellationToken cancellationToken = default) =>
		EnqueueAsync(new DeliveryNoteAdded
		{
			OrderId = e.OrderId, User = e.User, TransactionId = context.TransactionId, OccurredAt = e.OccurredOn,
			Text = e.Text,
		}, cancellationToken);

	public Task HandleAsync(OrderShippedDomainEvent e, CancellationToken cancellationToken = default) =>
		EnqueueAsync(new OrderShipped
		{
			OrderId = e.OrderId, User = e.User, TransactionId = context.TransactionId, OccurredAt = e.OccurredOn,
		}, cancellationToken);

	private async Task EnqueueAsync<T>(T integrationEvent, CancellationToken cancellationToken)
		where T : OrderIntegrationEvent
	{
		var batch = batches.ForOrder(integrationEvent.OrderId);

		await batch.EnqueueAsync(
			integrationEvent,
			new OutboxEnqueueRequest([Destinations.OrderEvents], typeof(T).Name, eventVersion: 1)
			{
				// Must equal the batch's partition: order, outbox records and counter commit together.
				PartitionKey = integrationEvent.OrderId,

				// The heart of the sample. ForKey is recreated in every transaction; the library
				// keys a counter document by the key, so numbers continue across transactions,
				// and the dispatcher releases n+1 only after n is delivered.
				Sequence = OutboxSequence.ForKey(OrderingKeys.For(integrationEvent.OrderId)),
			},
			cancellationToken);
	}
}
