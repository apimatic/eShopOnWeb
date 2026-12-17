using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class PaymentMethodsByOwnerSpec : Specification<PaymentMethod>
{
    public PaymentMethodsByOwnerSpec(string ownerId)
    {
        Query
            .Where(p => p.OwnerId == ownerId && p.DeletedAt == null)
            .OrderByDescending(p => p.CreatedAt);
    }
}
