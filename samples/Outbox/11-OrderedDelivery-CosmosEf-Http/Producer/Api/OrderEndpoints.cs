using Microsoft.EntityFrameworkCore;
using Outbox.Samples.OrderedCosmosEf.Producer.Application;
using Outbox.Samples.OrderedCosmosEf.Producer.Domain;
using Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Api;

public sealed record PlaceOrderRequest(string Customer);

public sealed record OrderLineRequest(string Sku, int Qty);

public sealed record AddLinesRequest(IReadOnlyList<OrderLineRequest>? Lines);

public sealed record IssueInvoiceRequest(decimal Amount);

public sealed record ShippingAddressRequest(string Street, string City, string PostalCode, string Country);

public sealed record DeliveryNoteRequest(string Text);

public static class OrderEndpoints
{
	/// <summary>Identifies the acting user (user A runs the workflow, user B adds fulfilment details).</summary>
	public const string UserHeader = "X-User";

	/// <summary>A Cosmos transactional batch holds at most 100 operations: the order replace, the sequence counter and one outbox record per line.</summary>
	public const int MaxLinesPerRequest = 98;

	public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
	{
		var orders = app.MapGroup("/orders");

		orders.MapPost("/", (PlaceOrderRequest request, HttpRequest http, OrderUnitOfWorkRunner runner, CancellationToken ct) =>
			ExecuteAsync(async () =>
			{
				var orderId = Guid.NewGuid().ToString();
				var retries = await runner.CreateAsync(orderId, request.Customer, UserOf(http), ct);
				return Results.Created($"/orders/{orderId}", new { orderId, retries });
			}));

		orders.MapPost("/{id}/lines", (string id, AddLinesRequest request, HttpRequest http, OrderUnitOfWorkRunner runner, CancellationToken ct) =>
		{
			if (request.Lines is not { Count: > 0 } lines)
				return Task.FromResult(Results.BadRequest(new { error = "validation", message = "At least one line is required." }));

			if (lines.Count > MaxLinesPerRequest)
				return Task.FromResult(Results.BadRequest(new { error = "validation", message = $"At most {MaxLinesPerRequest} lines per request." }));

			var user = UserOf(http);

			// All lines in ONE unit of work: their events share one transactionId and are contiguous.
			return ExecuteAsync(async () => Changed(id, await runner.RunAsync(
				id,
				order =>
				{
					foreach (var line in lines)
						order.AddLine(line.Sku, line.Qty, user);
				},
				ct)));
		});

		orders.MapPost("/{id}/invoice", (string id, IssueInvoiceRequest request, HttpRequest http, OrderUnitOfWorkRunner runner, CancellationToken ct) =>
			ExecuteAsync(async () => Changed(id, await runner.RunAsync(id, order => order.IssueInvoice(request.Amount, UserOf(http)), ct))));

		orders.MapPut("/{id}/shipping-address", (string id, ShippingAddressRequest request, HttpRequest http, OrderUnitOfWorkRunner runner, CancellationToken ct) =>
			ExecuteAsync(async () => Changed(id, await runner.RunAsync(
				id,
				order => order.SetShippingAddress(request.Street, request.City, request.PostalCode, request.Country, UserOf(http)),
				ct))));

		orders.MapPost("/{id}/delivery-notes", (string id, DeliveryNoteRequest request, HttpRequest http, OrderUnitOfWorkRunner runner, CancellationToken ct) =>
			ExecuteAsync(async () => Changed(id, await runner.RunAsync(id, order => order.AddDeliveryNote(request.Text, UserOf(http)), ct))));

		orders.MapPost("/{id}/ship", (string id, HttpRequest http, OrderUnitOfWorkRunner runner, CancellationToken ct) =>
			ExecuteAsync(async () => Changed(id, await runner.RunAsync(id, order => order.Ship(UserOf(http)), ct))));

		// Read through EF: proves the documents written by the SDK batch round-trip through the EF model.
		orders.MapGet("/{id}", async (string id, OrdersDbContext db, ProducerStats stats, CancellationToken ct) =>
		{
			var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.OrderId == id, ct);

			return order is null
				? Results.NotFound(new { error = "not-found", orderId = id })
				: Results.Ok(new { order = OrderDocumentMapper.ToDocument(order), etag = order.ETag, retries = stats.RetriesFor(id) });
		});

		return app;
	}

	private static string UserOf(HttpRequest http) =>
		http.Headers[UserHeader].FirstOrDefault() is { Length: > 0 } user ? user : "anonymous";

	private static IResult Changed(string orderId, int retries) => Results.Ok(new { orderId, retries });

	private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
	{
		try
		{
			return await action();
		}
		catch (OrderDomainException ex)
		{
			return Results.Conflict(new { error = "rule", message = ex.Message });
		}
		catch (OrderNotFoundException ex)
		{
			return Results.NotFound(new { error = "not-found", message = ex.Message });
		}
		catch (OrderConcurrencyException ex)
		{
			// Retries exhausted (or a duplicate create). Any other failure is a 500. Usually nothing was
			// written, but a timeout or 503 during the batch is ambiguous: check GET /orders/{id} before retrying.
			return Results.Conflict(new { error = "concurrency", kind = ex.Kind, message = ex.Message });
		}
	}
}
