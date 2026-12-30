using System;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas. All wire names use snake_case.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard,
    bool RequireBillingAddress, bool RequireShippingAddress)
{
    public SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? PriceInCents;
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) ||
            string.IsNullOrWhiteSpace(currency) || price is null or < 0 ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
    }
}

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string? Reference, Customer Customer, Product? Product,
    string State, string Currency, long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt)
{
    public Subscription ToSubscription()
    {
        if (Id <= 0 || Product == null || string.IsNullOrWhiteSpace(State))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        return new Subscription(Id, Product.ToPlan(Currency, ProductPriceInCents),
            State, NextAssessmentAt ?? CurrentPeriodEndsAt);
    }
}
