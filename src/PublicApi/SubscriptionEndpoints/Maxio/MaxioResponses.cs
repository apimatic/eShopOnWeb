using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed record SiteEnvelope(Site? Site);
internal sealed record Site(string? Currency);
internal sealed record ProductEnvelope(Product? Product);
internal sealed record CustomerEnvelope(Customer? Customer);
internal sealed record SubscriptionEnvelope(Subscription? Subscription);
internal sealed record Customer(long Id, string? Reference);

internal sealed record Product(
    string? Handle, string? Name, string? Description, int? Interval,
    [property: JsonPropertyName("price_in_cents")] long? PriceInCents,
    [property: JsonPropertyName("interval_unit")] string? IntervalUnit,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt,
    [property: JsonPropertyName("require_credit_card")] bool? RequireCreditCard)
{
    public SubscriptionPlan ToPlan(string? currency, long? price) =>
        !string.IsNullOrWhiteSpace(Handle) && !string.IsNullOrWhiteSpace(Name) &&
        !string.IsNullOrWhiteSpace(currency) && price is >= 0 && Interval is > 0 &&
        !string.IsNullOrWhiteSpace(IntervalUnit)
            ? new(Handle, Name, Description, price.Value, currency, Interval.Value, IntervalUnit)
            : throw BillingException.InvalidResponse();
}

internal sealed record Subscription(
    long Id, string? Reference, string? State, string? Currency, Product? Product, Customer? Customer,
    [property: JsonPropertyName("product_price_in_cents")] long? ProductPriceInCents,
    [property: JsonPropertyName("next_assessment_at")] DateTimeOffset? NextAssessmentAt)
{
    public ShopperSubscription ToShopperSubscription(long customerId) =>
        Id > 0 && Customer?.Id == customerId && Product is not null && !string.IsNullOrWhiteSpace(State)
            ? new(Id, Product.ToPlan(Currency, ProductPriceInCents), State, NextAssessmentAt)
            : throw BillingException.InvalidResponse();
}
