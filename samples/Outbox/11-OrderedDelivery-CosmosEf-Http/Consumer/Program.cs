using System.Text.Json;
using Outbox.Samples.OrderedCosmosEf.Consumer;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<OrderingStore>();

var app = builder.Build();

// The outbox HTTP destination: both dispatcher nodes post here.
app.MapPost("/events", async (HttpRequest request, OrderingStore store, ILogger<Program> logger, CancellationToken ct) =>
{
	var headers = request.Headers;
	var orderingKey = Uri.UnescapeDataString(headers["x-outbox-ordering-key"].FirstOrDefault() ?? string.Empty);

	if (orderingKey.Length == 0 || !long.TryParse(headers["x-outbox-sequence-number"].FirstOrDefault(), out var seq))
		return Results.BadRequest(new { error = "Every event in this sample is sequenced: x-outbox-ordering-key and x-outbox-sequence-number are required." });

	JsonDocument? body = null;

	try
	{
		body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
	}
	catch (JsonException ex)
	{
		// A 500 would be retried and then dead-lettered, which blocks the order's sequence: record the event without its body fields.
		logger.LogWarning(ex, "Unreadable JSON body on {OrderingKey} seq {Seq}; recording the event without body fields.", orderingKey, seq);
	}

	using (body)
	{
		var root = body?.RootElement ?? default;

		var received = new ReceivedEvent(
			seq,
			headers["x-event-type"].FirstOrDefault() ?? "unknown",
			headers["x-event-id"].FirstOrDefault() ?? string.Empty,
			headers["x-outbox-id"].FirstOrDefault() ?? string.Empty,
			StringOf(root, "transactionId"),
			StringOf(root, "user"),
			int.TryParse(headers["x-outbox-attempt"].FirstOrDefault(), out var attempt) ? attempt : 0,
			DateTimeOffset.UtcNow);

		var (outcome, violation) = store.Record(orderingKey, StringOf(root, "orderId"), received);

		logger.LogInformation("{Outcome} {OrderingKey} seq {Seq} {EventType} by {User} (attempt {Attempt})",
			outcome, orderingKey, seq, received.EventType, received.User, received.Attempt);

		if (violation is not null)
			logger.LogError("Ordering violation {Kind} on {OrderingKey} seq {Seq} {EventType} by {User}: {Detail}",
				violation.Kind, violation.OrderingKey, violation.Seq, violation.EventType, violation.User, violation.Detail);

		// Always 2xx: duplicates are expected (at-least-once) and violations are recorded. An error status
		// would be retried, then dead-lettered, which blocks the order's sequence and hides the violation.
		return Results.NoContent();
	}
});

app.MapGet("/results", (OrderingStore store) => Results.Ok(store.Results()));

app.MapDelete("/results", (OrderingStore store) =>
{
	store.Clear();
	return Results.NoContent();
});

app.MapGet("/health", () => Results.Ok("healthy"));

app.MapGet("/", () => Results.Ok(new
{
	Sample = "11-OrderedDelivery-CosmosEf-Http (Consumer)",
	Description = "Accepts each order's events strictly by x-outbox-sequence-number, ignores duplicates (same seq and eventId), and records gaps, sequence collisions, out-of-order arrivals and changes after shipment as violations.",
	Endpoints = new[]
	{
		"POST   /events    the outbox HTTP destination",
		"GET    /results   per-order sequences, duplicates and violations",
		"DELETE /results   reset all state",
		"GET    /health    liveness probe",
	},
}));

await app.RunAsync();

static string? StringOf(JsonElement root, string name) =>
	root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
		? value.ToString()
		: null;
