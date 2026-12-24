using System;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Only deserialize the billing fields we need. Never return Maxio's customer or payment details.
internal record SiteResponse(Site Site);
internal record Site(string Currency);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string Handle, string Name, long? PriceInCents, int? Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, ProductFamily ProductFamily)
{
    public SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? PriceInCents;
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price is not >= 0
            || string.IsNullOrWhiteSpace(currency) || Interval is not > 0 || string.IsNullOrWhiteSpace(IntervalUnit))
        {
            throw new JsonException();
        }

        return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval.Value, IntervalUnit);
    }
}

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string Reference, Customer Customer, Product Product,
    long? ProductPriceInCents, string Currency, string State, DateTimeOffset? NextAssessmentAt)
{
    public Subscription ToSubscription()
    {
        if (Id <= 0 || string.IsNullOrWhiteSpace(State) || Product == null)
        {
            throw new JsonException();
        }

        return new Subscription(Id, Product.ToPlan(Currency, ProductPriceInCents), State, NextAssessmentAt);
    }
}
