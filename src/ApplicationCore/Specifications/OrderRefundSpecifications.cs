using System.Collections.Generic;
using System.Linq;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class OrderRefundsByOrderIdSpec : Specification<OrderRefund>
{
    public OrderRefundsByOrderIdSpec(int orderId)
    {
        Query.Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt);
    }
}

public class OrderRefundsByOrderIdsSpec : Specification<OrderRefund>
{
    public OrderRefundsByOrderIdsSpec(IReadOnlyCollection<int> orderIds)
    {
        Query.Where(r => orderIds.Contains(r.OrderId))
            .OrderBy(r => r.CreatedAt);
    }
}
