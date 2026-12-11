using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

public static class CosmosClientFactory
{
	/// <summary>The application-owned client. The outbox requires one in DI and never creates its own,
	/// because an outbox write is only transactional on the batch the business write uses.</summary>
	public static CosmosClient Create(OrdersCosmosSettings settings)
	{
		var options = new CosmosClientOptions
		{
			// The DTOs and the library's outbox documents both declare explicit property names,
			// which win over this policy.
			SerializerOptions = new CosmosSerializationOptions
			{
				PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase,
			},
		};

		if (settings.TrustSelfSignedCertificate)
		{
			options.ConnectionMode = ConnectionMode.Gateway;
			options.HttpClientFactory = CreateTrustingHttpClient;
		}

		return new CosmosClient(settings.Endpoint, settings.Key, options);
	}

	/// <summary>Applies the same emulator settings to EF Core's own Cosmos client.</summary>
	public static void ConfigureEf(CosmosDbContextOptionsBuilder cosmos, OrdersCosmosSettings settings)
	{
		if (settings.TrustSelfSignedCertificate)
		{
			cosmos.ConnectionMode(ConnectionMode.Gateway);
			cosmos.HttpClientFactory(CreateTrustingHttpClient);
		}
	}

	// Emulator only: it serves a self-signed certificate. Against a real account this would let a
	// proxy impersonate Cosmos, which is why it is gated behind configuration.
	private static HttpClient CreateTrustingHttpClient() => new(new HttpClientHandler
	{
		ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
	});
}
