using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of the response envelopes in maxio-spec/maxio/components/schemas.
internal record ProductResponse(Product? Product);
internal record CustomerResponse(Customer? Customer);
internal record SubscriptionResponse(MaxioSubscription? Subscription);
internal record Customer(long Id, string? Reference);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Name, string? Handle, long? PriceInCents, int Interval, string? IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
{
    public SubscriptionPlan ToPlan(long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Handle) ||
            string.IsNullOrWhiteSpace(IntervalUnit) || Interval <= 0 || (subscribedPrice ?? PriceInCents) is not long price)
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(Handle, Name, price, Interval, IntervalUnit);
    }
}

internal record MaxioSubscription(long Id, string? State, string? Currency, DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt, long? ProductPriceInCents, Product? Product, Customer? Customer)
{
    public Subscription ToSubscription(Customer owner)
    {
        if (Id <= 0 || Product == null || string.IsNullOrWhiteSpace(State) || string.IsNullOrWhiteSpace(Currency) ||
            Customer?.Id != owner.Id || Customer.Reference != owner.Reference)
            throw new BillingException(BillingFailure.InvalidResponse);

        var nextBillingDate = State is "canceled" or "expired" or "failed_to_create"
            ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
        return new Subscription(Id, Product.ToPlan(ProductPriceInCents), Currency, State, nextBillingDate);
    }
}
