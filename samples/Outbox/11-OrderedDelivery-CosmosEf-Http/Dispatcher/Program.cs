using DNV.Outbox.Core;
using DNV.Outbox.Cosmos;
using DNV.Outbox.Hosting;
using DNV.Outbox.Http;
using Microsoft.Azure.Cosmos;

var builder = Host.CreateApplicationBuilder(args);

var cosmos = builder.Configuration.GetSection("Cosmos");
var endpoint = cosmos["Endpoint"] ?? throw new InvalidOperationException("Cosmos:Endpoint is not configured.");
var key = cosmos["Key"] ?? throw new InvalidOperationException("Cosmos:Key is not configured.");
var databaseId = cosmos["DatabaseId"] ?? "sales11";
var containerId = cosmos["ContainerId"] ?? "orders";
var instanceId = builder.Configuration["Outbox:Dispatcher:InstanceId"] ?? Environment.MachineName;
var consumerEndpoint = new Uri(builder.Configuration["Outbox:ConsumerEndpoint"] ?? "http://localhost:5012/events");

// 1. The same client configuration as the Producer: camelCase serializer, emulator certificate.
builder.Services.AddSingleton(_ =>
{
	var options = new CosmosClientOptions
	{
		SerializerOptions = new CosmosSerializationOptions { PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase },
	};

	if (cosmos.GetValue<bool>("TrustSelfSignedCertificate"))
	{
		// Emulator only - see the Producer's CosmosClientFactory.
		options.ConnectionMode = ConnectionMode.Gateway;
		options.HttpClientFactory = () => new HttpClient(new HttpClientHandler
		{
			ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
		});
	}

	return new CosmosClient(endpoint, key, options);
});

// ConfigureRequest runs inside the destination, which has no access to DI; the logger is assigned
// after Build() and captured by the callback.
ILogger? deliveryLogger = null;

// 2. The outbox store is the Producer's container. The Producer provisions it; dispatchers never do.
builder.Services.AddOutbox()
	.UseCosmos(options =>
	{
		options.DatabaseId = databaseId;
		options.ContainerId = containerId;
		// Must match the Producer's OrdersCosmosSettings.PartitionKeyPath.
		options.PartitionKeyPath = "/orderId";
		options.AutoProvision = false;
	})
	// 3. The destination is plain HTTP. Ordering does not come from the transport: the dispatcher
	//    sends an ordering key's records one at a time, in sequence, and the headers
	//    x-outbox-ordering-key / x-outbox-sequence-number let the consumer verify it.
	//    "order-events" must match the Producer's Destinations.OrderEvents.
	.AddHttpDestination("order-events", http =>
	{
		http.Endpoint = consumerEndpoint;
		http.ConfigureRequest = (_, message) => deliveryLogger?.LogInformation(
			"[{Node}] Sending {OrderingKey} seq {Seq} {EventType} (attempt {Attempt})",
			instanceId, message.OrderingKey, message.SequenceNumber, message.EventType, message.AttemptCount);
	})
	// 4. Two nodes, one store. Claims are leases on individual records, so the nodes never deliver
	//    the same record concurrently while its claim is live (DestinationTimeout < ClaimDuration),
	//    and a sequence group is only ever advanced by its head.
	.AddDispatcher(dispatcher =>
	{
		dispatcher.InstanceId = instanceId;
		dispatcher.BatchSize = 20;
		dispatcher.PollInterval = TimeSpan.FromMilliseconds(500);
		dispatcher.ErrorBackoff = TimeSpan.FromSeconds(2);

		// Short leases so a killed node's records come back quickly. DestinationTimeout plus the
		// renewal margin stays inside ClaimDuration, so no renewal is ever needed for one send.
		dispatcher.ClaimDuration = TimeSpan.FromSeconds(30);
		dispatcher.DestinationTimeout = TimeSpan.FromSeconds(10);
	});

var host = builder.Build();
deliveryLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Outbox.Samples.OrderedCosmosEf.Dispatcher");
deliveryLogger.LogInformation("Dispatcher {Node} delivering from {Database}/{Container} to {Endpoint}.", instanceId, databaseId, containerId, consumerEndpoint);

await host.RunAsync();
