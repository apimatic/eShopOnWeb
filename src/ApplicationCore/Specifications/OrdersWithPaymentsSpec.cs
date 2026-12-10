using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

/// <summary>Every order that has a payment, with its refunds (reconciliation filters by event time in memory).</summary>
public class OrdersWithPaymentsSpec : Specification<Order>
{
    public OrdersWithPaymentsSpec()
    {
        Query.Where(o => o.Payment != null).AsNoTracking();
        Query.Include(o => o.Payment).ThenInclude(p => p!.Refunds);
    }
}
