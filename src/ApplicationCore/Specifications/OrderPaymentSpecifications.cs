using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class OrderByIdWithItemsSpecification : Specification<Order>
{
    public OrderByIdWithItemsSpecification(int orderId)
    {
        Query.Where(o => o.Id == orderId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered);
    }
}

public class OrdersByBuyerWithItemsSpecification : Specification<Order>
{
    public OrdersByBuyerWithItemsSpecification(string buyerId)
    {
        Query.Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.OrderDate);
    }
}

public class AllOrdersWithItemsSpecification : Specification<Order>
{
    public AllOrdersWithItemsSpecification()
    {
        Query.Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered);
    }
}
