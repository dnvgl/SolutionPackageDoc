using System.Net;
using DNV.Application.Abstractions;
using DNV.Application.Abstractions.UoW;
using DNV.Domain.Seedwork;
using DNV.Outbox.Abstractions;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Options;
using Outbox.Samples.OrderedCosmosEf.Producer.Domain;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

/// <summary>
/// The EF Core model of the orders container, and the SolutionPackage unit-of-work provider.
/// </summary>
/// <remarks>
/// EF Core 10's Cosmos provider writes one document per request, with no transaction. This context
/// therefore never calls base.SaveChangesAsync. It turns the tracked changes into operations on
/// the scope's <see cref="DNV.Outbox.Cosmos.ICosmosOutboxBatch"/>, which already holds the outbox
/// records the integration-event handlers enqueued. One transactional batch then commits the order
/// and its events together. (EF Core 11 adds Cosmos transactional batches; see the README.)
/// </remarks>
public sealed class OrdersDbContext(
	DbContextOptions<OrdersDbContext> options,
	IOrderBatchAccessor batches,
	CosmosClient cosmosClient,
	IOptions<OrdersCosmosSettings> settings) : DbContext(options), IUoWProvider
{
	public DbSet<Order> Orders => Set<Order>();

	/// <summary>The tracked aggregates that still have domain events to publish.</summary>
	public IReadOnlyCollection<Entity> ChangedEntities =>
		ChangeTracker.Entries<Order>()
			.Select(e => e.Entity)
			.Where(o => o.DomainEvents is { Count: > 0 })
			.Cast<Entity>()
			.ToList();

	/// <summary>Nothing to do: the repository is constructed with this same context instance.</summary>
	public void JoinUoW<T>(IRepository<T> repository)
		where T : Entity, IAggregateRoot
	{
	}

	public override int SaveChanges() =>
		throw new NotSupportedException("Use SaveChangesAsync. Synchronous saves would bypass the transactional batch.");

	public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
		throw new NotSupportedException("Use SaveChangesAsync. Synchronous saves would bypass the transactional batch.");

	// IUoWProvider.SaveChangesAsync(CancellationToken) is implemented by DbContext's public
	// SaveChangesAsync(CancellationToken), which calls this override - both paths are atomic.
	public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
	{
		ChangeTracker.DetectChanges();

		var staged = new List<(Order Order, bool IsNew, string? OriginalETag)>();
		foreach (var entry in ChangeTracker.Entries<Order>())
		{
			switch (entry.State)
			{
				case EntityState.Added:
					staged.Add((entry.Entity, true, null));
					break;

				case EntityState.Deleted:
					throw new NotSupportedException("Deleting orders is out of scope for this sample.");

				// Adding a line or a note adds only an OWNED entry; the Order entry itself stays
				// Unchanged. So "unchanged" orders must be checked through their navigations.
				case EntityState.Modified:
				case EntityState.Unchanged when IsDirty(entry):
					staged.Add((entry.Entity, false, entry.Property(o => o.ETag).OriginalValue));
					break;
			}
		}

		if (staged.Count == 0)
			return 0;

		if (staged.Count > 1)
		{
			throw new InvalidOperationException(
				"One unit of work can change only one order: a Cosmos transactional batch spans one partition.");
		}

		var (order, isNew, originalETag) = staged[0];
		var batch = batches.ForOrder(order.OrderId);
		var document = OrderDocumentMapper.ToDocument(order);

		if (isNew)
		{
			batch.CreateItem(document);
		}
		else
		{
			// Optimistic concurrency on the business document: the replace only succeeds if no
			// other unit of work replaced the order since this one read it.
			var etag = originalETag ?? throw new InvalidOperationException($"Order '{order.OrderId}' has no ETag.");
			batch.ReplaceItem(document.Id, document, etag);
		}

		try
		{
			await batch.ExecuteAsync(cancellationToken);
		}
		catch (OutboxSequenceConflictException ex)
		{
			// Must come first: it derives from OutboxTransactionException.
			throw new OrderConcurrencyException(OrderConcurrencyException.Sequence, order.OrderId, ex);
		}
		catch (OutboxTransactionException ex)
		{
			// The order replace is staged before the counter operation, so a concurrent commit
			// usually fails on the ORDER ETag (412). The library cannot know which business
			// operation that was, so it reports a plain OutboxTransactionException. Re-read to
			// classify it.
			var kind = await ClassifyAsync(order.OrderId, isNew, originalETag, ex, cancellationToken);
			if (kind is null)
				throw;

			throw new OrderConcurrencyException(kind, order.OrderId, ex);
		}

		// ETags are not written back: the scope ends with the request, and the next unit of work
		// reloads the order.
		if (acceptAllChangesOnSuccess)
			ChangeTracker.AcceptAllChanges();

		return staged.Count;
	}

	protected override void OnModelCreating(ModelBuilder modelBuilder)
	{
		modelBuilder.HasDefaultContainer(settings.Value.ContainerId);

		modelBuilder.Entity<Order>(order =>
		{
			order.HasKey(o => o.Id);
			order.HasPartitionKey(o => o.OrderId);

			// Every name is explicit, so the documents written through the SDK batch by
			// OrderDocumentMapper read back through EF unchanged.
			order.Property(o => o.Id).ToJsonProperty("id");
			order.Property(o => o.OrderId).ToJsonProperty("orderId");
			order.Property(o => o.Customer).ToJsonProperty("customer");
			order.Property(o => o.Status).ToJsonProperty("status").HasConversion<string>();
			order.Property(o => o.ETag).IsETagConcurrency();

			// Entity.DomainEvents is a collection of the abstract Event type; EF cannot map it, and
			// domain events are never persisted anyway.
			order.Ignore(o => o.DomainEvents);

			// IsComplete(false) is essential. With one entity type in the container, EF 10 omits the
			// discriminator filter, and a partition query then tries to materialize the outbox and
			// sequence-counter documents that share the partition ("No discriminators matched").
			order.HasDiscriminator<string>("docType").HasValue(OrderDocument.OrderDocType).IsComplete(false);

			order.OwnsMany(o => o.Lines, line =>
			{
				line.ToJsonProperty("lines");
				line.Property(l => l.Sku).ToJsonProperty("sku");
				line.Property(l => l.Qty).ToJsonProperty("qty");
				line.Property(l => l.AddedBy).ToJsonProperty("addedBy");
			});

			order.OwnsOne(o => o.Invoice, invoice =>
			{
				invoice.ToJsonProperty("invoice");
				invoice.Property(i => i.Number).ToJsonProperty("number");
				invoice.Property(i => i.Amount).ToJsonProperty("amount");
				invoice.Property(i => i.IssuedBy).ToJsonProperty("issuedBy");
			});

			order.OwnsOne(o => o.ShippingAddress, address =>
			{
				address.ToJsonProperty("shippingAddress");
				address.Property(a => a.Street).ToJsonProperty("street");
				address.Property(a => a.City).ToJsonProperty("city");
				address.Property(a => a.PostalCode).ToJsonProperty("postalCode");
				address.Property(a => a.Country).ToJsonProperty("country");
				address.Property(a => a.SetBy).ToJsonProperty("setBy");
			});

			order.OwnsMany(o => o.DeliveryNotes, note =>
			{
				note.ToJsonProperty("deliveryNotes");
				note.Property(n => n.Text).ToJsonProperty("text");
				note.Property(n => n.AddedBy).ToJsonProperty("addedBy");
			});
		});
	}

	/// <summary>True when any owned entry reachable from <paramref name="entry"/> is not Unchanged.</summary>
	private static bool IsDirty(EntityEntry entry)
	{
		foreach (var navigation in entry.Navigations)
		{
			switch (navigation)
			{
				case ReferenceEntry { TargetEntry: { } target }:
					if (target.State != EntityState.Unchanged || IsDirty(target))
						return true;
					break;

				case CollectionEntry { CurrentValue: { } items }:
					foreach (var item in items)
					{
						var itemEntry = entry.Context.Entry(item);
						if (itemEntry.State != EntityState.Unchanged || IsDirty(itemEntry))
							return true;
					}

					break;
			}
		}

		return false;
	}

	/// <summary>Decides whether a failed batch lost a race, or failed for another reason (null).</summary>
	private async Task<string?> ClassifyAsync(
		string orderId,
		bool isNew,
		string? originalETag,
		OutboxTransactionException batchFailure,
		CancellationToken cancellationToken)
	{
		var container = cosmosClient.GetContainer(settings.Value.DatabaseId, settings.Value.ContainerId);
		using var current = await container.ReadItemStreamAsync(orderId, new PartitionKey(orderId), cancellationToken: cancellationToken);

		// 404: the order is gone, so the batch did not lose a race. Any other failure (429, 503)
		// must surface, with the batch failure as its cause: returning null would hide a retryable
		// ETag conflict.
		if (current.StatusCode == HttpStatusCode.NotFound)
			return null;

		if (!current.IsSuccessStatusCode)
		{
			throw new InvalidOperationException(
				$"Batch for order {orderId} failed and the re-read returned {(int)current.StatusCode}; cannot classify the failure.",
				batchFailure);
		}

		if (isNew)
			return OrderConcurrencyException.Exists;

		return string.Equals(current.Headers.ETag, originalETag, StringComparison.Ordinal)
			? null
			: OrderConcurrencyException.ETag;
	}
}
