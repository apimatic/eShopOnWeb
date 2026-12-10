using System;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

/// <summary>Orders that have a provider payment authorized at or before <paramref name="authorizedNoLaterThan"/>.</summary>
public class OrdersWithPaymentSpecification : Specification<Order>
{
    public OrdersWithPaymentSpecification(DateTimeOffset authorizedNoLaterThan)
    {
        Query.Where(o => o.Payment != null && o.Payment.AuthorizedAt <= authorizedNoLaterThan);
    }
}
