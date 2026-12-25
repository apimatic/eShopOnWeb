using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// These DTOs contain only the fields used from the corresponding OpenAPI schemas.
public sealed class ProductEnvelope { public MaxioProduct Product { get; set; } = new(); }
public sealed class CustomerEnvelope { public MaxioCustomer Customer { get; set; } = new(); }
public sealed class SubscriptionEnvelope { public MaxioSubscription Subscription { get; set; } = new(); }
public sealed class SiteEnvelope { public MaxioSite Site { get; set; } = new(); }
public sealed class MaxioSite { public string Currency { get; set; } = string.Empty; [JsonPropertyName("relationship_invoicing_enabled")] public bool RelationshipInvoicingEnabled { get; set; } }
public sealed class MaxioCustomer { public long Id { get; set; } public string? Reference { get; set; } }
public sealed class MaxioProduct
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    [JsonPropertyName("price_in_cents")] public long PriceInCents { get; set; }
    public int Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
    [JsonPropertyName("require_credit_card")] public bool RequireCreditCard { get; set; }
}
public sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public string? Currency { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    public MaxioProduct? Product { get; set; }
    public MaxioCustomer? Customer { get; set; }
    [JsonPropertyName("product_price_in_cents")] public long ProductPriceInCents { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; set; }
}
public record SubscriptionPlan(string Handle, string? Name, string? Description, long PriceInCents, string Currency, int Interval, string? IntervalUnit, bool RequiresPaymentMethod, string PaymentCollectionMethod);
public record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingDate, DateTimeOffset? NextAssessmentAt, string? PaymentCollectionMethod);
