using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record ProductResponse(Product? Product);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily)
{
    public SubscriptionPlan ToPlan(long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? PriceInCents;
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(Handle, Name, price.Value, Interval, IntervalUnit);
    }
}

internal record SubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents,
    string? State, string? Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt)
{
    public Subscription ToSubscription(Customer owner)
    {
        if (Id <= 0 || string.IsNullOrWhiteSpace(State) || Product == null ||
            (Customer != null && (Customer.Id != owner.Id || (Customer.Reference != null && Customer.Reference != owner.Reference))))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new Subscription(Id, Product.ToPlan(ProductPriceInCents), State, Currency, NextAssessmentAt ?? CurrentPeriodEndsAt);
    }
}
