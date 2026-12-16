using System.Collections.Generic;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class PaymentMethodsByBuyerSpec : Specification<PaymentMethod>
{
    public PaymentMethodsByBuyerSpec(string buyerId)
    {
        Query.Where(p => p.BuyerId == buyerId)
            .OrderByDescending(p => p.CreatedAt);
    }
}

public class PaymentMethodByIdAndBuyerSpec : Specification<PaymentMethod>
{
    public PaymentMethodByIdAndBuyerSpec(int id, string buyerId)
    {
        Query.Where(p => p.Id == id && p.BuyerId == buyerId);
    }
}
