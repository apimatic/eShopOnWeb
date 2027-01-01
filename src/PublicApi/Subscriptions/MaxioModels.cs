using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public sealed record Plan(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);
public sealed record Subscription(long Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public sealed record SubscribeRequest(string? PlanHandle);

internal sealed class ProductEnvelope { public Product Product { get; set; } = null!; }
internal sealed class Product
{
    public string? Handle { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string IntervalUnit { get; set; } = "";
    public bool? RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}
internal sealed class SiteEnvelope { public Site Site { get; set; } = null!; }
internal sealed class Site { public string Currency { get; set; } = ""; public bool? RelationshipInvoicingEnabled { get; set; } }
internal sealed class CustomerEnvelope { public Customer Customer { get; set; } = null!; }
internal sealed class Customer { public long Id { get; set; } public string? Reference { get; set; } }
internal sealed class SubscriptionEnvelope { public MaxioSubscription Subscription { get; set; } = null!; }
internal sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string State { get; set; } = "";
    public long? ProductPriceInCents { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public Product? Product { get; set; }
    public Customer? Customer { get; set; }
}
