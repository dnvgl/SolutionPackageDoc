using DNV.Domain.Seedwork;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Domain;

/// <summary>The SolutionPackage enumeration of this aggregate's domain event types.</summary>
public sealed record OrderEventType : EventType
{
	private const string EventNamespace = "sales11/order";

	public static readonly OrderEventType Placed = new("placed", "Order placed");
	public static readonly OrderEventType LineAdded = new("line-added", "Order line added");
	public static readonly OrderEventType InvoiceIssued = new("invoice-issued", "Invoice issued");
	public static readonly OrderEventType Confirmed = new("confirmed", "Order confirmed");
	public static readonly OrderEventType ShippingAddressSet = new("shipping-address-set", "Shipping address set");
	public static readonly OrderEventType DeliveryNoteAdded = new("delivery-note-added", "Delivery note added");
	public static readonly OrderEventType Shipped = new("shipped", "Order shipped");

	private OrderEventType(string id, string name)
		: base(EventNamespace, id, name)
	{
	}
}

// Every domain event class MUST be public. UnitOfWork publishes with
// eventHub.PublishAsync((dynamic)e) from another assembly; for an inaccessible type the runtime
// binder falls back to the base Event type, MediatR finds no handler, and the outbox record is
// silently never written.

/// <summary>Common shape: which order, and which user caused the change.</summary>
public abstract class OrderDomainEvent(Order order, string user) : Event(order)
{
	public string OrderId { get; } = order.OrderId;

	public string User { get; } = user;
}

public sealed class OrderPlacedDomainEvent(Order order, string user) : OrderDomainEvent(order, user)
{
	public string Customer { get; } = order.Customer;

	public override EventType EventType => OrderEventType.Placed;
}

public sealed class OrderLineAddedDomainEvent(Order order, string user, string sku, int qty) : OrderDomainEvent(order, user)
{
	public string Sku { get; } = sku;

	public int Qty { get; } = qty;

	public override EventType EventType => OrderEventType.LineAdded;
}

public sealed class InvoiceIssuedDomainEvent(Order order, string user, string number, decimal amount) : OrderDomainEvent(order, user)
{
	public string Number { get; } = number;

	public decimal Amount { get; } = amount;

	public override EventType EventType => OrderEventType.InvoiceIssued;
}

public sealed class OrderConfirmedDomainEvent(Order order, string user) : OrderDomainEvent(order, user)
{
	public override EventType EventType => OrderEventType.Confirmed;
}

public sealed class ShippingAddressSetDomainEvent(Order order, string user, ShippingAddress address) : OrderDomainEvent(order, user)
{
	public ShippingAddress Address { get; } = address;

	public override EventType EventType => OrderEventType.ShippingAddressSet;
}

public sealed class DeliveryNoteAddedDomainEvent(Order order, string user, string text) : OrderDomainEvent(order, user)
{
	public string Text { get; } = text;

	public override EventType EventType => OrderEventType.DeliveryNoteAdded;
}

public sealed class OrderShippedDomainEvent(Order order, string user) : OrderDomainEvent(order, user)
{
	public override EventType EventType => OrderEventType.Shipped;
}

/// <summary>A business rule rejected the operation. Never retried; the API returns 409.</summary>
public sealed class OrderDomainException(string message) : Exception(message);
