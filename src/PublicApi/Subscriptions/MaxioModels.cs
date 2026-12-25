using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public sealed class MaxioProductEnvelope { public MaxioProduct? Product { get; set; } }
public sealed class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? InitialChargeInCents { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool? InitialChargeAfterTrial { get; set; }
    public int? ExpirationInterval { get; set; }
    public string? ExpirationIntervalUnit { get; set; }
    public bool Taxable { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public bool RequireCreditCard { get; set; }
}
public sealed class MaxioCustomerEnvelope { public MaxioCustomer? Customer { get; set; } }
public sealed class MaxioCustomer { public long Id { get; set; } public string? Reference { get; set; } }
public sealed class MaxioSubscriptionEnvelope { public MaxioSubscription? Subscription { get; set; } }
public sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public long ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public string? Currency { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}
public sealed class MaxioSiteEnvelope { public MaxioSite? Site { get; set; } }
public sealed class MaxioSite { public string? Currency { get; set; } public bool RelationshipInvoicingEnabled { get; set; } }

public sealed record SubscriptionPlan(string Handle, string? Name, string? Description, long PriceInCents, string? Currency, int Interval, string? IntervalUnit, bool PaymentMethodRequired, long? InitialChargeInCents, bool? InitialChargeAfterTrial, long? TrialPriceInCents, int? TrialInterval, string? TrialIntervalUnit, int? ExpirationInterval, string? ExpirationIntervalUnit, bool Taxable);
public sealed record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingDate, DateTimeOffset? NextAssessmentAt);
public sealed class SubscribeRequest { public string? PlanHandle { get; set; } }
