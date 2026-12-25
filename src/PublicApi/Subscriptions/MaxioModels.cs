using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public sealed class MaxioEnvelope<T>
{
    [JsonPropertyName("product")] public T? Product { get; set; }
    [JsonPropertyName("customer")] public T? Customer { get; set; }
    [JsonPropertyName("subscription")] public T? Subscription { get; set; }
    [JsonPropertyName("site")] public T? Site { get; set; }
}

public sealed class MaxioProduct
{
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("price_in_cents")] public long PriceInCents { get; set; }
    [JsonPropertyName("interval")] public int Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
    [JsonPropertyName("require_credit_card")] public bool RequireCreditCard { get; set; }
}
public sealed class MaxioCustomer
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
}
public sealed class MaxioSubscription
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("product_price_in_cents")] public long PriceInCents { get; set; }
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    [JsonPropertyName("balance_in_cents")] public long BalanceInCents { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? NextBillingDate { get; set; }
    [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; set; }
    [JsonPropertyName("product")] public MaxioProduct? Product { get; set; }
    [JsonPropertyName("customer")] public MaxioCustomer? Customer { get; set; }
}
public sealed class MaxioSite
{
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("test")] public bool Test { get; set; }
    [JsonPropertyName("relationship_invoicing_enabled")] public bool RelationshipInvoicingEnabled { get; set; }
}
public record SubscriptionPlan(string Handle, string? Name, string? Description, long PriceInCents, string? Currency, int Interval, string? IntervalUnit, bool RequireCreditCard, string PaymentCollectionMethod);
public record SubscriptionView(long Id, string? ProductHandle, string? ProductName, long PriceInCents, string? Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingDate, DateTimeOffset? NextAssessmentAt, string? PaymentCollectionMethod, long BalanceInCents);
public record SubscribeRequest(string? ProductHandle);
