namespace Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

/// <summary>The "Cosmos" configuration section.</summary>
public sealed class OrdersCosmosSettings
{
	public const string SectionName = "Cosmos";

	/// <summary>Orders, outbox records and sequence counters share this partition key path.</summary>
	public const string PartitionKeyPath = "/orderId";

	public string Endpoint { get; set; } = string.Empty;

	public string Key { get; set; } = string.Empty;

	public bool TrustSelfSignedCertificate { get; set; }

	public string DatabaseId { get; set; } = "sales11";

	public string ContainerId { get; set; } = "orders";

	/// <summary>RU/s for the container, applied only when AutoProvision creates it.</summary>
	public int ProvisionedThroughput { get; set; } = 400;

	/// <summary>Development only: delete the database at startup (verify.ps1 sets this).</summary>
	public bool ResetDatabase { get; set; }

	public void Validate()
	{
		if (string.IsNullOrWhiteSpace(Endpoint))
			throw new InvalidOperationException("Cosmos:Endpoint is not configured.");
		if (string.IsNullOrWhiteSpace(Key))
			throw new InvalidOperationException("Cosmos:Key is not configured.");
		if (ProvisionedThroughput < 400 || ProvisionedThroughput % 100 != 0)
			throw new InvalidOperationException("Cosmos:ProvisionedThroughput must be at least 400 RU/s and a multiple of 100.");
	}
}
