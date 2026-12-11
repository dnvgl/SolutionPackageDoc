using System.Linq.Expressions;
using DNV.Application.Abstractions;
using DNV.Application.Abstractions.UoW;
using Microsoft.EntityFrameworkCore;
using Outbox.Samples.OrderedCosmosEf.Producer.Domain;

namespace Outbox.Samples.OrderedCosmosEf.Producer.Infrastructure;

/// <summary>The SolutionPackage repository over EF. Writes only mark change-tracker state; the unit of
/// work commits them.</summary>
public sealed class OrderRepository : IRepository<Order>
{
	private readonly OrdersDbContext _db;

	public OrderRepository(OrdersDbContext db, IUoWProvider unitOfWork)
	{
		_db = db;
		unitOfWork.JoinUoW(this);
	}

	// Id and partition key together let EF issue a point read rather than a query.
	public Task<Order?> GetAsync(string id, CancellationToken cancellationToken = default) =>
		_db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.OrderId == id, cancellationToken);

	public async Task<IEnumerable<Order>> FindAsync(Expression<Func<Order, bool>> predict, CancellationToken cancellationToken = default) =>
		await _db.Orders.Where(predict).ToListAsync(cancellationToken);

	public Order Add(Order entity)
	{
		_db.Orders.Add(entity);
		return entity;
	}

	// Loaded orders are already tracked, and DbSet.Update on a tracked graph would mark every owned
	// entry Modified. Only attach orders that are not tracked yet.
	public void Update(Order entity)
	{
		if (_db.Entry(entity).State == EntityState.Detached)
			_db.Orders.Update(entity);
	}

	public void Delete(Order entity) =>
		throw new NotSupportedException("Deleting orders is out of scope for this sample.");
}
