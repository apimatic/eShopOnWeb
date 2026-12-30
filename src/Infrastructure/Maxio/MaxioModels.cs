using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas. The API wraps each list item individually.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
{
    public SubscriptionPlan ToPlan(string currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price is null
            || string.IsNullOrWhiteSpace(currency) || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
        {
            throw new BillingException(BillingError.InvalidResponse);
        }

        return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
    }
}

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, string? Reference, string State, DateTimeOffset? NextAssessmentAt,
    long? ProductPriceInCents, string Currency, Product? Product, Customer Customer)
{
    public SubscriptionDetails ToDetails()
    {
        if (Id <= 0 || Product is null || string.IsNullOrWhiteSpace(State))
        {
            throw new BillingException(BillingError.InvalidResponse);
        }

        return new SubscriptionDetails(Id, Product.ToPlan(Currency, ProductPriceInCents), State, NextAssessmentAt);
    }
}
