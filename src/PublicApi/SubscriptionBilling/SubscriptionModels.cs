using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>A plan that a shopper can subscribe to.</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string BillingInterval => $"{Interval} {IntervalUnit}".Trim();

    /// <summary>Internal detail used when creating a card-less subscription.</summary>
    [JsonIgnore]
    public string PaymentCollectionMethod { get; set; } = string.Empty;
}

/// <summary>A subscription as shown in the shopper's account.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}

public sealed class SubscriptionCatalog
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public string? Currency { get; set; }
}

public sealed class SubscriptionResult
{
    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when an existing subscription was returned instead of creating a new one.</summary>
    public bool AlreadySubscribed { get; set; }
}
