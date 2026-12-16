using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class PaymentMethodsByOwnerSpec : Specification<PaymentMethod>
{
    public PaymentMethodsByOwnerSpec(string ownerId)
    {
        Query.Where(p => p.OwnerId == ownerId)
            .OrderByDescending(p => p.CreatedAt);
    }
}

public class PaymentMethodByIdAndOwnerSpec : Specification<PaymentMethod>
{
    public PaymentMethodByIdAndOwnerSpec(int paymentMethodId, string ownerId)
    {
        Query.Where(p => p.Id == paymentMethodId && p.OwnerId == ownerId);
    }
}
