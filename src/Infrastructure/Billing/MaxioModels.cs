using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Only deserialize the fields used for enrollment and confirmation.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle);
internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard)
{
    public SubscriptionPlan ToPlan(string currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null ||
            string.IsNullOrWhiteSpace(currency) || Interval < 1 || string.IsNullOrWhiteSpace(IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
    }
}

internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, DateTimeOffset? NextAssessmentAt, string Currency,
    long? ProductPriceInCents, Customer Customer, Product? Product)
{
    public Subscription ToSubscription(Customer owner)
    {
        if (Id <= 0 || string.IsNullOrWhiteSpace(State) || Customer != owner || Product == null)
            throw new BillingException(BillingFailure.InvalidResponse);

        return new Subscription(Id, Product.ToPlan(Currency, ProductPriceInCents), State, NextAssessmentAt);
    }
}
