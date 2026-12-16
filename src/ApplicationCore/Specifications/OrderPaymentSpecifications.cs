using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class OrderWithDetailsByIdSpec : Specification<Order>
{
    public OrderWithDetailsByIdSpec(int orderId)
    {
        Query
            .Where(order => order.Id == orderId)
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Refunds);
    }
}

public class OrdersByBuyerWithDetailsSpec : Specification<Order>
{
    public OrdersByBuyerWithDetailsSpec(string buyerId)
    {
        Query
            .Where(order => order.BuyerId == buyerId)
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Refunds);
    }
}

public class AllOrdersWithDetailsSpec : Specification<Order>
{
    public AllOrdersWithDetailsSpec()
    {
        Query
            .Include(order => order.OrderItems)
                .ThenInclude(item => item.ItemOrdered)
            .Include(order => order.Refunds);
    }
}

public class OrderRefundsByOrderIdSpec : Specification<OrderRefund>
{
    public OrderRefundsByOrderIdSpec(int orderId)
    {
        Query.Where(refund => refund.OrderId == orderId);
    }
}
