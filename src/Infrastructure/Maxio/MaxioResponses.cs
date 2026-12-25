using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal record CustomerResponse(Customer? Customer)
{
    public Customer RequireOwner(string reference) => Customer is { Id: > 0 } && Customer.Reference == reference
        ? Customer : throw new BillingException(BillingFailure.Upstream);
}

internal record Customer(long Id, string? Reference);
internal record ProductResponse(Product? Product);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
    DateTimeOffset? ArchivedAt, ProductFamily? ProductFamily)
{
    public SubscriptionPlan ToPlan(long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? PriceInCents;
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null
            || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
            throw new BillingException(BillingFailure.Upstream);

        return new SubscriptionPlan(Handle, Name, price.Value, Interval, IntervalUnit);
    }
}

internal record SubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription(long Id, string? State, Customer? Customer, Product? Product,
    long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt, string? Currency)
{
    public Subscription ToSubscription(Customer owner)
    {
        if (Id <= 0 || string.IsNullOrWhiteSpace(State) || Customer != owner || Product == null)
            throw new BillingException(BillingFailure.Upstream);

        // The subscribed version's price can differ from today's catalog price.
        return new Subscription(Id, Product.ToPlan(ProductPriceInCents), State,
            NextAssessmentAt ?? CurrentPeriodEndsAt, Currency);
    }
}
