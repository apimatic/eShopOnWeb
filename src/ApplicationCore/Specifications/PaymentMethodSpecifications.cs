using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class PaymentMethodsByOwnerSpecification : Specification<PaymentMethod>
{
    public PaymentMethodsByOwnerSpecification(string ownerId)
    {
        Query.Where(p => p.OwnerId == ownerId && !p.IsDeleted)
            .OrderByDescending(p => p.CreatedAt);
    }
}

public class PaymentMethodByIdAndOwnerSpecification : Specification<PaymentMethod>
{
    public PaymentMethodByIdAndOwnerSpecification(int paymentMethodId, string ownerId)
    {
        Query.Where(p => p.Id == paymentMethodId && p.OwnerId == ownerId && !p.IsDeleted);
    }
}
