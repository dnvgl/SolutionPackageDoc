using System.Collections.Concurrent;
using Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Application;

public sealed record ProducerStatsSnapshot(long Commits, long EtagConflicts, long SequenceConflicts, int OrdersWithRetries);

/// <summary>Singleton counters, exposed by GET /stats so verify.ps1 can show that races happened.</summary>
public sealed class ProducerStats
{
	private readonly ConcurrentDictionary<string, int> _retriesByOrder = new();
	private long _commits;
	private long _etagConflicts;
	private long _sequenceConflicts;

	public void RecordCommit() => Interlocked.Increment(ref _commits);

	public void RecordConflict(string orderId, string kind)
	{
		if (kind == OrderConcurrencyException.ETag)
			Interlocked.Increment(ref _etagConflicts);
		else if (kind == OrderConcurrencyException.Sequence)
			Interlocked.Increment(ref _sequenceConflicts);

		_retriesByOrder.AddOrUpdate(orderId, 1, static (_, count) => count + 1);
	}

	public int RetriesFor(string orderId) => _retriesByOrder.GetValueOrDefault(orderId);

	public ProducerStatsSnapshot Snapshot() => new(
		Interlocked.Read(ref _commits),
		Interlocked.Read(ref _etagConflicts),
		Interlocked.Read(ref _sequenceConflicts),
		_retriesByOrder.Count);
}
