using DNV.Outbox.Abstractions;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Application;

/// <summary>The outbox destination name. The Dispatcher maps it to the consumer's HTTP endpoint.</summary>
public static class Destinations
{
	public const string OrderEvents = "order-events";
}

/// <summary>All events of one order share one keyed sequence, so they are delivered in commit order.</summary>
public static class OrderingKeys
{
	public static string For(string orderId) => $"order-{orderId}";
}

/// <summary>
/// The fields every order integration event carries. <see cref="TransactionId"/> is shared by all
/// events of one unit of work, which lets the consumer prove a transaction's events stay contiguous.
/// Serialized with System.Text.Json web defaults, so the body is camelCase.
/// </summary>
public abstract record OrderIntegrationEvent : IIntegrationEvent
{
	public required string OrderId { get; init; }

	public required string User { get; init; }

	public required Guid TransactionId { get; init; }

	public required DateTimeOffset OccurredAt { get; init; }
}

public sealed record OrderPlaced : OrderIntegrationEvent
{
	public required string Customer { get; init; }
}

public sealed record OrderLineAdded : OrderIntegrationEvent
{
	public required string Sku { get; init; }

	public required int Qty { get; init; }
}

public sealed record InvoiceIssued : OrderIntegrationEvent
{
	public required string Number { get; init; }

	public required decimal Amount { get; init; }
}

public sealed record OrderConfirmed : OrderIntegrationEvent;

public sealed record ShippingAddressSet : OrderIntegrationEvent
{
	public required string Street { get; init; }

	public required string City { get; init; }

	public required string PostalCode { get; init; }

	public required string Country { get; init; }
}

public sealed record DeliveryNoteAdded : OrderIntegrationEvent
{
	public required string Text { get; init; }
}

public sealed record OrderShipped : OrderIntegrationEvent;
