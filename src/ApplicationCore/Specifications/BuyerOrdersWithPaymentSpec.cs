using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class BuyerOrdersWithPaymentSpec : Specification<Order>
{
    public BuyerOrdersWithPaymentSpec(string buyerId)
    {
        Query.Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id)
            .AsNoTracking();
        Query.Include(o => o.OrderItems).ThenInclude(i => i.ItemOrdered);
        Query.Include(o => o.Payment).ThenInclude(p => p!.Refunds);
    }
}
