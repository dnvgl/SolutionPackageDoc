using System.Net;
using DNV.Application.Abstractions;
using DNV.Application.Abstractions.UoW;
using DNV.Domain.EventHub.MediatR.Extensions;
using DNV.Outbox.Core;
using DNV.Outbox.Cosmos;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Outbox.Samples.OrderedCosmosEf.Producer.Api;
using Outbox.Samples.OrderedCosmosEf.Producer.Application;
using Outbox.Samples.OrderedCosmosEf.Producer.Domain;
using Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

var cosmosSection = builder.Configuration.GetSection(OrdersCosmosSettings.SectionName);
var settings = cosmosSection.Get<OrdersCosmosSettings>() ?? new OrdersCosmosSettings();
settings.Validate();
builder.Services.Configure<OrdersCosmosSettings>(cosmosSection);

// 1. The application owns the CosmosClient. The outbox requires one and never creates its own.
builder.Services.AddSingleton(_ => CosmosClientFactory.Create(settings));

// 2. EF Core maps, queries and tracks the Order aggregate. Not pooled: the context has scoped
//    dependencies (the batch accessor).
builder.Services.AddDbContext<OrdersDbContext>(options =>
	options.UseCosmos(
		settings.Endpoint,
		settings.Key,
		settings.DatabaseId,
		cosmos => CosmosClientFactory.ConfigureEf(cosmos, settings)));

// 3. The SolutionPackage unit of work. The DbContext IS the provider, so the repository and the
//    unit of work share one context instance per scope.
builder.Services.AddScoped<IUoWProvider>(sp => sp.GetRequiredService<OrdersDbContext>());
builder.Services.AddScoped<IRepository<Order>, OrderRepository>();
builder.Services.AddScoped<IOrderBatchAccessor, OrderBatchAccessor>();
builder.Services.AddScoped<UnitOfWorkContext>();
builder.Services.AddMrEventHub(typeof(Program).Assembly);

// 4. The outbox, in the SAME container and partition as the orders - the only scope in which a
//    Cosmos write is atomic. The Producer only enqueues: no dispatcher, no destination client.
builder.Services.AddOutbox()
	.UseCosmos(options =>
	{
		options.DatabaseId = settings.DatabaseId;
		options.ContainerId = settings.ContainerId;
		options.PartitionKeyPath = OrdersCosmosSettings.PartitionKeyPath;

		// Development convenience: the Producer creates the database and container at startup.
		options.AutoProvision = true;
		// Applied only when AutoProvision creates the container. The emulator enforces RU/s unless
		// started with /DisableRateLimiting; verify.ps1 raises it to 10000 for its concurrent run.
		options.ProvisionedThroughput = settings.ProvisionedThroughput;
	})
	.AddDestination(Destinations.OrderEvents);

builder.Services.AddSingleton<ProducerStats>();
builder.Services.AddSingleton<OrderUnitOfWorkRunner>();

var app = builder.Build();

// Before RunAsync, so it completes before the provisioning hosted service recreates the database.
if (settings.ResetDatabase)
	await ResetDatabaseAsync(app.Services.GetRequiredService<CosmosClient>(), settings.DatabaseId, app.Logger);

app.MapOrderEndpoints();

app.MapGet("/stats", (ProducerStats stats) => Results.Ok(stats.Snapshot()));

// Readiness: answers only once AutoProvision has created the container.
app.MapGet("/health", async (CosmosClient client, CancellationToken ct) =>
{
	try
	{
		await client.GetContainer(settings.DatabaseId, settings.ContainerId).ReadContainerAsync(cancellationToken: ct);
		return Results.Ok("healthy");
	}
	catch (CosmosException ex)
	{
		return Results.Problem($"Cosmos is not ready: {ex.StatusCode}.", statusCode: 503);
	}
	catch (HttpRequestException ex)
	{
		return Results.Problem($"Cannot reach Cosmos at {settings.Endpoint}: {ex.Message}", statusCode: 503);
	}
});

app.MapGet("/", () => Results.Ok(new
{
	Sample = "11-OrderedDelivery-CosmosEf-Http (Producer)",
	Description = "Two users change the same order concurrently. Each change is a SolutionPackage unit of work that commits the order document and its integration events in ONE Cosmos transactional batch, numbered by OutboxSequence.ForKey(\"order-{id}\").",
	Cosmos = new { settings.Endpoint, settings.DatabaseId, settings.ContainerId, OrdersCosmosSettings.PartitionKeyPath },
	UserHeader = OrderEndpoints.UserHeader,
	Endpoints = new[]
	{
		"POST /orders                        { customer }                           user A places an order",
		"POST /orders/{id}/lines             { lines: [{ sku, qty }] }              user A, only while Placed",
		"POST /orders/{id}/invoice           { amount }                             user A, Placed -> Confirmed",
		"PUT  /orders/{id}/shipping-address  { street, city, postalCode, country }  user B, before shipping",
		"POST /orders/{id}/delivery-notes    { text }                               user B, before shipping",
		"POST /orders/{id}/ship                                                     user A, Confirmed + address",
		"GET  /orders/{id}                   the order, read back through EF Core",
		"GET  /stats                         commits and conflict retries",
		"GET  /health                        readiness probe",
	},
}));

await app.RunAsync();

static async Task ResetDatabaseAsync(CosmosClient client, string databaseId, ILogger logger)
{
	try
	{
		await client.GetDatabase(databaseId).DeleteAsync();
		logger.LogWarning("Deleted Cosmos database '{DatabaseId}' because Cosmos:ResetDatabase is true.", databaseId);
	}
	catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
	{
		// Nothing to reset.
	}
}
