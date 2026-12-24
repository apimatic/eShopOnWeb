using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas, serialized as snake_case.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool? RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record CustomerResponse(Customer Customer);
internal record SubscriptionResponse(Subscription Subscription);
internal record Customer(long Id, string? Reference);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard,
    bool RequireBillingAddress, bool RequireShippingAddress)
{
    public SubscriptionPlan ToPlan(long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
            throw new BillingException(BillingError.InvalidResponse);

        return new SubscriptionPlan(Handle, Name, subscribedPrice ?? PriceInCents ??
            throw new BillingException(BillingError.InvalidResponse), Interval, IntervalUnit);
    }
}

internal record Subscription(long Id, string State, string Currency, Product? Product,
    Customer? Customer, long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt)
{
    public ShopperSubscription ToSubscription()
    {
        if (Id <= 0 || Product == null || string.IsNullOrWhiteSpace(State) || string.IsNullOrWhiteSpace(Currency))
            throw new BillingException(BillingError.InvalidResponse);

        // The subscribed version can differ from today's catalog price.
        return new ShopperSubscription(Id, Product.ToPlan(ProductPriceInCents), Currency, State,
            NextAssessmentAt ?? CurrentPeriodEndsAt);
    }
}
