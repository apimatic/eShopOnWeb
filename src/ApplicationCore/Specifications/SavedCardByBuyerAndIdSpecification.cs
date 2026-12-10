using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class SavedCardByBuyerAndIdSpecification : Specification<SavedCard>
{
    public SavedCardByBuyerAndIdSpecification(string buyerId, int paymentMethodId)
    {
        Query.Where(c => c.BuyerId == buyerId && c.Id == paymentMethodId);
    }
}
