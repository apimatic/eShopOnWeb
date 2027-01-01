using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit, bool RequiresPaymentMethod,
    long? InitialChargeInCents, long? TrialPriceInCents, int? TrialInterval, string? TrialIntervalUnit, bool Taxable,
    string PaymentCollectionMethod);
public record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingDate, int? Interval, string? IntervalUnit, string? PaymentCollectionMethod);

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public bool AcceptInvoiceBilling { get; set; }
}

internal class Envelope<T>
{
    [JsonPropertyName("customer")] public T? Customer { get; set; }
    [JsonPropertyName("product")] public T? Product { get; set; }
    [JsonPropertyName("subscription")] public T? Subscription { get; set; }
    [JsonPropertyName("site")] public T? Site { get; set; }
}

internal class MaxioCustomer
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
}
internal class MaxioSite
{
    [JsonPropertyName("currency")] public string Currency { get; set; } = "";
    [JsonPropertyName("relationship_invoicing_enabled")] public bool RelationshipInvoicingEnabled { get; set; }
    public string InvoiceMethod => RelationshipInvoicingEnabled ? "remittance" : "invoice";
}
internal class MaxioProduct
{
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("price_in_cents")] public long PriceInCents { get; set; }
    [JsonPropertyName("interval")] public int Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string IntervalUnit { get; set; } = "";
    [JsonPropertyName("require_credit_card")] public bool RequiresPaymentMethod { get; set; }
    [JsonPropertyName("initial_charge_in_cents")] public long? InitialChargeInCents { get; set; }
    [JsonPropertyName("trial_price_in_cents")] public long? TrialPriceInCents { get; set; }
    [JsonPropertyName("trial_interval")] public int? TrialInterval { get; set; }
    [JsonPropertyName("trial_interval_unit")] public string? TrialIntervalUnit { get; set; }
    [JsonPropertyName("taxable")] public bool Taxable { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
    [JsonPropertyName("product_family")] public MaxioFamily? ProductFamily { get; set; }
}
internal class MaxioFamily
{
    [JsonPropertyName("handle")] public string? Handle { get; set; }
}
internal class MaxioSubscription
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("product_price_in_cents")] public long PriceInCents { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    [JsonPropertyName("customer")] public MaxioCustomer? Customer { get; set; }
    [JsonPropertyName("product")] public MaxioProduct? Product { get; set; }
}
