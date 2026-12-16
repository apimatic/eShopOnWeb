using System;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class OrdersInDateRangeSpec : Specification<Order>
{
    public OrdersInDateRangeSpec(DateTimeOffset from, DateTimeOffset to)
    {
        Query.Where(o => o.OrderDate >= from && o.OrderDate <= to)
            .OrderBy(o => o.OrderDate);
    }
}

public class AllOrdersSpec : Specification<Order>
{
    public AllOrdersSpec()
    {
        Query.Include(o => o.OrderItems)
            .OrderBy(o => o.OrderDate);
    }
}

public class AllOrderRefundsSpec : Specification<OrderRefund>
{
    public AllOrderRefundsSpec()
    {
        Query.OrderBy(r => r.CreatedAt);
    }
}
