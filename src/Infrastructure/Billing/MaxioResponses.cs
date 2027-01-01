using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed record SiteResponse(Site Site);
internal sealed record Site(string Currency, bool? RelationshipInvoicingEnabled);
internal sealed record CustomerResponse(Customer? Customer);
internal sealed record Customer(long Id, string? Reference);
internal sealed record ProductResponse(Product Product);
internal sealed record Family(string? Handle);
internal sealed record Product(string? Handle, string? Name, long? PriceInCents, int Interval,
    string? IntervalUnit, DateTimeOffset? ArchivedAt, Family? ProductFamily)
{
    public SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
        {
            throw new BillingException();
        }

        return new SubscriptionPlan(Handle, Name, subscribedPrice ?? PriceInCents ?? throw new BillingException(),
            currency, Interval, IntervalUnit);
    }
}

internal sealed record SubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string? State, string? Currency, DateTimeOffset? NextAssessmentAt,
    long? ProductPriceInCents, Product? Product, Customer? Customer)
{
    public Subscription ToSubscription(Customer owner)
    {
        if (Id <= 0 || string.IsNullOrWhiteSpace(State) || string.IsNullOrWhiteSpace(Currency) ||
            Product is null || Customer?.Id != owner.Id ||
            (Customer.Reference is not null && Customer.Reference != owner.Reference))
        {
            throw new BillingException();
        }

        return new Subscription(Id, Product.ToPlan(Currency, ProductPriceInCents), State, NextAssessmentAt);
    }
}
