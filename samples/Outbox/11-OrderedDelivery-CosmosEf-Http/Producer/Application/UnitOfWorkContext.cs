namespace Outbox.Samples.OrderedCosmosEf.Producer.Application;

/// <summary>Scoped. The runner creates a new scope per attempt, so each attempt gets a new id.</summary>
public sealed class UnitOfWorkContext
{
	public Guid TransactionId { get; } = Guid.CreateVersion7();
}
