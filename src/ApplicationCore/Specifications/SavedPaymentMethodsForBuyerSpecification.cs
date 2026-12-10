using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

/// <summary>A buyer's saved cards. Removed cards are excluded unless <paramref name="includeDeleted"/> is set.</summary>
public class SavedPaymentMethodsForBuyerSpecification : Specification<SavedPaymentMethod>
{
    public SavedPaymentMethodsForBuyerSpecification(string buyerId, bool includeDeleted = false)
    {
        Query.Where(m => m.BuyerId == buyerId);
        if (!includeDeleted)
        {
            Query.Where(m => m.DeletedAt == null);
        }
        Query.OrderBy(m => m.Id);
    }
}
