using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? ProductHandle);
public sealed record PlanDto(string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit, bool PaymentMethodRequired, string PaymentCollectionMethod);
public sealed record SubscriptionDto(long Id, string? ProductHandle, string? ProductName, long PriceInCents, string? Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod, long BalanceInCents);

internal sealed class MaxioProductEnvelope
{
    [JsonPropertyName("product")] public MaxioProduct Product { get; set; } = null!;
}
internal sealed class MaxioProduct
{
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("price_in_cents")] public long PriceInCents { get; set; }
    [JsonPropertyName("interval")] public int Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string IntervalUnit { get; set; } = "";
    [JsonPropertyName("require_credit_card")] public bool RequireCreditCard { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
    public PlanDto ToDto(MaxioSite site) => new(Handle!, Name, Description, PriceInCents, site.Currency, Interval, IntervalUnit, RequireCreditCard, site.CollectionMethod);
}
internal sealed class MaxioCustomerEnvelope
{
    [JsonPropertyName("customer")] public MaxioCustomer Customer { get; set; } = null!;
}
internal sealed class MaxioCustomer
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
}
internal sealed class MaxioSubscriptionEnvelope
{
    [JsonPropertyName("subscription")] public MaxioSubscription Subscription { get; set; } = null!;
}
internal sealed class MaxioSubscription
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    [JsonPropertyName("balance_in_cents")] public long BalanceInCents { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("reference")] public string? Reference { get; set; }
    [JsonPropertyName("customer")] public MaxioCustomer? Customer { get; set; }
    [JsonPropertyName("product")] public MaxioProduct? Product { get; set; }
    [JsonPropertyName("product_price_in_cents")] public long PriceInCents { get; set; }
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public SubscriptionDto ToDto() => new(Id, Product?.Handle, Product?.Name, PriceInCents, Currency, Product?.Interval, Product?.IntervalUnit, State, CurrentPeriodEndsAt, PaymentCollectionMethod, BalanceInCents);
}


internal sealed class MaxioSiteEnvelope
{
    [JsonPropertyName("site")] public MaxioSite Site { get; set; } = null!;
}
internal sealed class MaxioSite
{
    [JsonPropertyName("currency")] public string Currency { get; set; } = "";
    [JsonPropertyName("relationship_invoicing_enabled")] public bool RelationshipInvoicingEnabled { get; set; }
    public string CollectionMethod => RelationshipInvoicingEnabled ? "remittance" : "invoice";
}
