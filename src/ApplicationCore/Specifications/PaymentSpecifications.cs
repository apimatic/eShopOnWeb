using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class PaymentByOrderIdSpecification : Specification<Payment>
{
    public PaymentByOrderIdSpecification(int orderId)
    {
        Query.Where(p => p.OrderId == orderId);
    }
}

public class PaymentRefundsByPaymentIdSpecification : Specification<PaymentRefund>
{
    public PaymentRefundsByPaymentIdSpecification(int paymentId)
    {
        Query.Where(r => r.PaymentId == paymentId)
            .OrderBy(r => r.CreatedAt);
    }
}

public class PaymentRefundsByOrderIdSpecification : Specification<PaymentRefund>
{
    public PaymentRefundsByOrderIdSpecification(int orderId)
    {
        Query.Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt);
    }
}
