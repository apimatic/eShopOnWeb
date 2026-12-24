using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Advanced Billing wraps both individual resources and each item of a collection.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(Subscription Subscription);

internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
{
    public SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? PriceInCents;
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price is null or < 0 ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit) || string.IsNullOrWhiteSpace(currency))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
    }
}

internal record Subscription(long Id, string Reference, Customer Customer, Product? Product, long? ProductPriceInCents,
    string Currency, string State, DateTimeOffset? NextAssessmentAt)
{
    public ShopperSubscription ToSubscription(Customer owner)
    {
        if (Id <= 0 || Customer != owner || Product == null || string.IsNullOrWhiteSpace(State))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        return new ShopperSubscription(Id, Product.ToPlan(Currency, ProductPriceInCents), State, NextAssessmentAt);
    }
}
