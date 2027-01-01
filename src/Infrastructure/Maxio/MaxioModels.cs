using System;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal record SiteResponse(Site Site);
internal record Site(string Currency, [property: JsonRequired] bool RelationshipInvoicingEnabled);
internal record FamilyResponse(Family ProductFamily);
internal record Family(long Id, string Handle, DateTimeOffset? ArchivedAt);
internal record ProductResponse(Product Product);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval,
    string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard, Family ProductFamily)
{
    public SubscriptionPlan ToPlan(string currency)
    {
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) ||
            PriceInCents is null || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit) ||
            string.IsNullOrWhiteSpace(currency))
        {
            throw new SubscriptionBillingException(BillingFailure.InvalidResponse);
        }

        return new(Handle, Name, PriceInCents.Value, currency, Interval, IntervalUnit);
    }
}

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, Customer Customer, Product? Product, string Currency,
    string State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt)
{
    public Subscription ToSubscription()
    {
        if (Id <= 0 || Product is null || string.IsNullOrWhiteSpace(State))
        {
            throw new SubscriptionBillingException(BillingFailure.InvalidResponse);
        }

        var nextBillingDate = NextAssessmentAt ?? (State == "active" ? CurrentPeriodEndsAt : null);
        return new(Id, Product.ToPlan(Currency), State, nextBillingDate);
    }
}
