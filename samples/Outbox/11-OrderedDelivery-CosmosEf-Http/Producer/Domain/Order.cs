using DNV.Domain.Seedwork;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Domain;

public enum OrderStatus
{
	Placed,
	Confirmed,
	Shipped,
}

/// <summary>
/// The order aggregate. Two users change it concurrently:
/// user A runs Place, AddLine, IssueInvoice, Ship (ordered by <see cref="Status"/>);
/// user B runs SetShippingAddress and AddDeliveryNote, allowed at any point before shipping.
/// </summary>
public sealed class Order : Entity, IAggregateRoot
{
	private readonly List<OrderLine> _lines = [];
	private readonly List<DeliveryNote> _deliveryNotes = [];

	// For EF materialization.
	private Order()
	{
	}

	/// <summary>Always equal to <see cref="Entity.Id"/>. EF Cosmos cannot map one property to both
	/// the document 'id' and the partition key 'orderId', so the value is stored twice.</summary>
	public string OrderId { get; private set; } = string.Empty;

	public string Customer { get; private set; } = string.Empty;

	public OrderStatus Status { get; private set; }

	public IReadOnlyList<OrderLine> Lines => _lines;

	public Invoice? Invoice { get; private set; }

	public ShippingAddress? ShippingAddress { get; private set; }

	public IReadOnlyList<DeliveryNote> DeliveryNotes => _deliveryNotes;

	/// <summary>The Cosmos '_etag', mapped by EF as the concurrency token.</summary>
	public string? ETag { get; private set; }

	public static Order Place(string orderId, string customer, string user)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
		if (string.IsNullOrWhiteSpace(customer))
			throw new OrderDomainException("A customer is required.");

		var order = new Order { Id = orderId, OrderId = orderId, Customer = customer, Status = OrderStatus.Placed };
		order.AddDomainEvent(new OrderPlacedDomainEvent(order, user));
		return order;
	}

	public void AddLine(string sku, int qty, string user)
	{
		if (Status != OrderStatus.Placed)
			throw new OrderDomainException($"Lines can only be added while the order is Placed; it is {Status}.");
		if (string.IsNullOrWhiteSpace(sku))
			throw new OrderDomainException("A SKU is required.");
		if (qty <= 0)
			throw new OrderDomainException("Quantity must be positive.");

		_lines.Add(new OrderLine(sku, qty, user));
		AddDomainEvent(new OrderLineAddedDomainEvent(this, user, sku, qty));
	}

	public void IssueInvoice(decimal amount, string user)
	{
		if (Status != OrderStatus.Placed)
			throw new OrderDomainException($"An invoice can only be issued while the order is Placed; it is {Status}.");
		if (_lines.Count == 0)
			throw new OrderDomainException("An invoice needs at least one order line.");
		if (amount <= 0)
			throw new OrderDomainException("The invoice amount must be positive.");

		Invoice = new Invoice($"INV-{OrderId[..8]}", amount, user);
		Status = OrderStatus.Confirmed;

		// Raised in this order, so they are enqueued - and delivered - in this order.
		AddDomainEvent(new InvoiceIssuedDomainEvent(this, user, Invoice.Number, amount));
		AddDomainEvent(new OrderConfirmedDomainEvent(this, user));
	}

	public void SetShippingAddress(string street, string city, string postalCode, string country, string user)
	{
		if (Status == OrderStatus.Shipped)
			throw new OrderDomainException("The shipping address cannot change after the order has shipped.");
		if (string.IsNullOrWhiteSpace(street) || string.IsNullOrWhiteSpace(city) || string.IsNullOrWhiteSpace(country))
			throw new OrderDomainException("Street, city and country are required.");

		ShippingAddress = new ShippingAddress(street, city, postalCode, country, user);
		AddDomainEvent(new ShippingAddressSetDomainEvent(this, user, ShippingAddress));
	}

	public void AddDeliveryNote(string text, string user)
	{
		if (Status == OrderStatus.Shipped)
			throw new OrderDomainException("Delivery notes cannot be added after the order has shipped.");
		if (string.IsNullOrWhiteSpace(text))
			throw new OrderDomainException("A delivery note needs text.");

		_deliveryNotes.Add(new DeliveryNote(text, user));
		AddDomainEvent(new DeliveryNoteAddedDomainEvent(this, user, text));
	}

	public void Ship(string user)
	{
		if (Status != OrderStatus.Confirmed)
			throw new OrderDomainException($"Only a Confirmed order can ship; it is {Status}.");
		if (ShippingAddress is null)
			throw new OrderDomainException("An order cannot ship without a shipping address.");

		Status = OrderStatus.Shipped;
		AddDomainEvent(new OrderShippedDomainEvent(this, user));
	}
}

// Owned types. EF binds the constructor parameters to the properties by name, and the private
// setters let it materialize them without making them mutable to callers.

public sealed class OrderLine(string sku, int qty, string addedBy)
{
	public string Sku { get; private set; } = sku;

	public int Qty { get; private set; } = qty;

	public string AddedBy { get; private set; } = addedBy;
}

public sealed class Invoice(string number, decimal amount, string issuedBy)
{
	public string Number { get; private set; } = number;

	public decimal Amount { get; private set; } = amount;

	public string IssuedBy { get; private set; } = issuedBy;
}

public sealed class ShippingAddress(string street, string city, string postalCode, string country, string setBy)
{
	public string Street { get; private set; } = street;

	public string City { get; private set; } = city;

	public string PostalCode { get; private set; } = postalCode;

	public string Country { get; private set; } = country;

	public string SetBy { get; private set; } = setBy;
}

public sealed class DeliveryNote(string text, string addedBy)
{
	public string Text { get; private set; } = text;

	public string AddedBy { get; private set; } = addedBy;
}
