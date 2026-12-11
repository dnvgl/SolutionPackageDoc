using Newtonsoft.Json;
using Outbox.Samples.OrderedCosmosEf.Producer.Domain;
using System.Text.Json.Serialization;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

// Both attribute sets, as the library's CosmosOutboxDocument does: the Cosmos SDK serializes with
// Newtonsoft, and the API returns the same DTO through System.Text.Json.
// No ETag and no DomainEvents: Cosmos owns '_etag', and domain events never leave the process.

public sealed class OrderDocument
{
	public const string OrderDocType = "Order";

	[JsonProperty("id"), JsonPropertyName("id")]
	public string Id { get; set; } = string.Empty;

	[JsonProperty("orderId"), JsonPropertyName("orderId")]
	public string OrderId { get; set; } = string.Empty;

	[JsonProperty("docType"), JsonPropertyName("docType")]
	public string DocType { get; set; } = OrderDocType;

	[JsonProperty("customer"), JsonPropertyName("customer")]
	public string Customer { get; set; } = string.Empty;

	[JsonProperty("status"), JsonPropertyName("status")]
	public string Status { get; set; } = string.Empty;

	[JsonProperty("lines"), JsonPropertyName("lines")]
	public List<OrderLineDocument> Lines { get; set; } = [];

	[JsonProperty("invoice"), JsonPropertyName("invoice")]
	public InvoiceDocument? Invoice { get; set; }

	[JsonProperty("shippingAddress"), JsonPropertyName("shippingAddress")]
	public ShippingAddressDocument? ShippingAddress { get; set; }

	[JsonProperty("deliveryNotes"), JsonPropertyName("deliveryNotes")]
	public List<DeliveryNoteDocument> DeliveryNotes { get; set; } = [];
}

public sealed class OrderLineDocument
{
	[JsonProperty("sku"), JsonPropertyName("sku")]
	public string Sku { get; set; } = string.Empty;

	[JsonProperty("qty"), JsonPropertyName("qty")]
	public int Qty { get; set; }

	[JsonProperty("addedBy"), JsonPropertyName("addedBy")]
	public string AddedBy { get; set; } = string.Empty;
}

public sealed class InvoiceDocument
{
	[JsonProperty("number"), JsonPropertyName("number")]
	public string Number { get; set; } = string.Empty;

	[JsonProperty("amount"), JsonPropertyName("amount")]
	public decimal Amount { get; set; }

	[JsonProperty("issuedBy"), JsonPropertyName("issuedBy")]
	public string IssuedBy { get; set; } = string.Empty;
}

public sealed class ShippingAddressDocument
{
	[JsonProperty("street"), JsonPropertyName("street")]
	public string Street { get; set; } = string.Empty;

	[JsonProperty("city"), JsonPropertyName("city")]
	public string City { get; set; } = string.Empty;

	[JsonProperty("postalCode"), JsonPropertyName("postalCode")]
	public string PostalCode { get; set; } = string.Empty;

	[JsonProperty("country"), JsonPropertyName("country")]
	public string Country { get; set; } = string.Empty;

	[JsonProperty("setBy"), JsonPropertyName("setBy")]
	public string SetBy { get; set; } = string.Empty;
}

public sealed class DeliveryNoteDocument
{
	[JsonProperty("text"), JsonPropertyName("text")]
	public string Text { get; set; } = string.Empty;

	[JsonProperty("addedBy"), JsonPropertyName("addedBy")]
	public string AddedBy { get; set; } = string.Empty;
}

public static class OrderDocumentMapper
{
	public static OrderDocument ToDocument(Order order) => new()
	{
		Id = order.Id ?? throw new InvalidOperationException("The order has no id."),
		OrderId = order.OrderId,
		Customer = order.Customer,
		Status = order.Status.ToString(),
		Lines = order.Lines.Select(l => new OrderLineDocument { Sku = l.Sku, Qty = l.Qty, AddedBy = l.AddedBy }).ToList(),
		Invoice = order.Invoice is { } i
			? new InvoiceDocument { Number = i.Number, Amount = i.Amount, IssuedBy = i.IssuedBy }
			: null,
		ShippingAddress = order.ShippingAddress is { } a
			? new ShippingAddressDocument { Street = a.Street, City = a.City, PostalCode = a.PostalCode, Country = a.Country, SetBy = a.SetBy }
			: null,
		DeliveryNotes = order.DeliveryNotes.Select(n => new DeliveryNoteDocument { Text = n.Text, AddedBy = n.AddedBy }).ToList(),
	};
}
