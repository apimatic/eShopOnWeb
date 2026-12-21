using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Application-level view of a plan available for subscription.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Price,
    int Interval,
    string IntervalUnit,
    string? PricePointName,
    bool RequiresPaymentMethod);

/// <summary>Application-level view of a Maxio subscription.</summary>
public sealed record SubscriptionView(
    long Id,
    string? PlanHandle,
    string PlanName,
    long PriceInCents,
    string Price,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? ActivatedAt,
    string? Reference);

public sealed record SubscribeResult(SubscriptionView Subscription, bool Created);

public static class Money
{
    public static string Format(long cents) =>
        string.Create(CultureInfo.InvariantCulture, $"${cents / 100m:N2}");
}

internal sealed class MaxioProductEnvelope
{
    public MaxioProduct Product { get; set; } = new();
}

internal sealed class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public bool RequireCreditCard { get; set; }
    public string? ProductPricePointName { get; set; }
    public MaxioProductFamily? ProductFamily { get; set; }
}

internal sealed class MaxioProductFamily
{
    public string? Handle { get; set; }
}

internal sealed class MaxioSite
{
    public bool RelationshipInvoicingEnabled { get; set; }
    public string? DefaultPaymentCollectionMethod { get; set; }
}

internal sealed class MaxioSiteEnvelope
{
    public MaxioSite Site { get; set; } = new();
}

internal sealed class MaxioCustomer
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? Email { get; set; }
}

internal sealed class MaxioCustomerEnvelope
{
    public MaxioCustomer Customer { get; set; } = new();
}

internal sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public long ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public MaxioProduct? Product { get; set; }
    public MaxioCustomer? Customer { get; set; }
}

internal sealed class MaxioSubscriptionEnvelope
{
    public MaxioSubscription Subscription { get; set; } = new();
}
