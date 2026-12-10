using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class RefundsByPaymentIdSpecification : Specification<RefundRecord>
{
    public RefundsByPaymentIdSpecification(int paymentId)
    {
        Query.Where(r => r.PaymentId == paymentId);
    }
}
