using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class PaymentRefundsByOrderSpec : Specification<PaymentRefund>
{
    public PaymentRefundsByOrderSpec(int orderId)
    {
        Query.Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt);
    }
}

public class AllPaymentRefundsSpec : Specification<PaymentRefund>
{
    public AllPaymentRefundsSpec()
    {
    }
}

public class AllOrdersSpec : Specification<Order>
{
    public AllOrdersSpec()
    {
        Query.Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered);
    }
}
