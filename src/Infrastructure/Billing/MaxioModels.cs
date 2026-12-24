using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal record ProductResponse(Product Product);
internal record CustomerResponse(Customer Customer);
internal record SubscriptionResponse(MaxioSubscription Subscription);

internal record Customer(long Id, string Reference);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily ProductFamily)
{
    public SubscriptionPlan ToPlan()
    {
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || PriceInCents is null or < 0 ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
            throw new BillingException(BillingError.InvalidResponse);

        return new SubscriptionPlan(Handle, Name, PriceInCents.Value, Interval, IntervalUnit);
    }
}

internal record MaxioSubscription(long Id, string Reference, Customer Customer, Product? Product,
    string Currency, string State, DateTimeOffset? NextAssessmentAt)
{
    public Subscription ToSubscription(Customer owner)
    {
        if (Id <= 0 || Customer != owner || Product == null || string.IsNullOrWhiteSpace(State) ||
            string.IsNullOrWhiteSpace(Currency))
            throw new BillingException(BillingError.InvalidResponse);

        return new Subscription(Id, Product.ToPlan(), Currency, State, NextAssessmentAt);
    }
}
