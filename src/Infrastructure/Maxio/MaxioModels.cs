using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas, serialized with snake_case.
internal record SiteResponse(Site Site);
internal record Site(string Currency);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record ProductResponse(Product Product);
internal record ProductFamily(string? Handle);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily)
{
    public SubscriptionPlan ToPlan(string currency)
    {
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || PriceInCents is null or < 0 ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit) || string.IsNullOrWhiteSpace(currency))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(Handle, Name, PriceInCents.Value, currency, Interval, IntervalUnit);
    }
}

internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, string Currency, Customer Customer, Product? Product,
    DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt)
{
    public Subscription ToSubscription()
    {
        if (Id <= 0 || string.IsNullOrWhiteSpace(State) || Product == null)
            throw new BillingException(BillingFailure.InvalidResponse);

        return new Subscription(Id, Product.ToPlan(Currency), State, NextAssessmentAt ?? CurrentPeriodEndsAt);
    }
}
