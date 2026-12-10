using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

/// <summary>An order with its items, payment and refunds; optionally restricted to one buyer.</summary>
public class OrderWithPaymentSpec : Specification<Order>, ISingleResultSpecification<Order>
{
    public OrderWithPaymentSpec(int orderId, string? buyerId = null, bool asNoTracking = false)
    {
        Query.Where(o => o.Id == orderId);
        if (buyerId is not null)
        {
            Query.Where(o => o.BuyerId == buyerId);
        }
        Query.Include(o => o.OrderItems).ThenInclude(i => i.ItemOrdered);
        Query.Include(o => o.Payment).ThenInclude(p => p!.Refunds);
        if (asNoTracking)
        {
            Query.AsNoTracking();
        }
    }
}
