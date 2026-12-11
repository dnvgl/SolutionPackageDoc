using DNV.Application.Abstractions;
using DNV.Application.Abstractions.Extensions;
using Outbox.Samples.OrderedCosmosEf.Producer.Domain;
using Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Application;

/// <summary>
/// Runs one change to one order as a SolutionPackage unit of work, and retries it when it loses a
/// race with a concurrent unit of work on the same order.
/// </summary>
public sealed class OrderUnitOfWorkRunner(
	IServiceScopeFactory scopeFactory,
	ProducerStats stats,
	ILogger<OrderUnitOfWorkRunner> logger)
{
	public const int MaxRetries = 5;

	/// <summary>Places a new order. Returns the number of conflict retries.</summary>
	public Task<int> CreateAsync(string orderId, string customer, string user, CancellationToken cancellationToken) =>
		ExecuteAsync(
			orderId,
			(repository, _) =>
			{
				repository.Add(Order.Place(orderId, customer, user));
				return Task.CompletedTask;
			},
			cancellationToken);

	/// <summary>Loads the order, applies <paramref name="change"/> and commits. Returns the number of conflict retries.</summary>
	/// <exception cref="OrderNotFoundException">No such order.</exception>
	/// <exception cref="OrderDomainException">A business rule rejected the change (not retried).</exception>
	/// <exception cref="OrderConcurrencyException">Still conflicting after <see cref="MaxRetries"/> retries.</exception>
	public Task<int> RunAsync(string orderId, Action<Order> change, CancellationToken cancellationToken) =>
		ExecuteAsync(
			orderId,
			async (repository, token) =>
			{
				var order = await repository.GetAsync(orderId, token) ?? throw new OrderNotFoundException(orderId);
				change(order);
			},
			cancellationToken);

	private async Task<int> ExecuteAsync(
		string orderId,
		Func<IRepository<Order>, CancellationToken, Task> work,
		CancellationToken cancellationToken)
	{
		for (var attempt = 1; ; attempt++)
		{
			// A NEW scope per attempt: a new DbContext (fresh read, fresh ETag), a new batch (fresh
			// sequence-counter read) and a new transactionId. Re-using the old scope would replay
			// the stale ETag and lose again.
			await using var scope = scopeFactory.CreateAsyncScope();
			var services = scope.ServiceProvider;
			var repository = services.GetRequiredService<IRepository<Order>>();
			using var unitOfWork = services.CreateUoW(autoCommit: false);

			try
			{
				await work(repository, cancellationToken);

				// Publishes the domain events (handlers enqueue on the batch), then calls
				// OrdersDbContext.SaveChangesAsync, which executes the one transactional batch.
				await unitOfWork.SaveAllEntitiesAsync(cancellationToken);

				stats.RecordCommit();
				return attempt - 1;
			}
			catch (OrderConcurrencyException ex) when (ex.IsRetryable)
			{
				stats.RecordConflict(orderId, ex.Kind);
				if (attempt > MaxRetries)
					throw;

				var delay = Random.Shared.Next(20, 201);
				logger.LogInformation(
					"Order {OrderId}: {Kind} conflict on attempt {Attempt}; retrying in {Delay} ms with a new unit of work.",
					orderId, ex.Kind, attempt, delay);
				await Task.Delay(delay, cancellationToken);
			}
		}
	}
}
