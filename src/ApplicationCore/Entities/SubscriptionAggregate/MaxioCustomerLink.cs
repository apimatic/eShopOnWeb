using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public static class LinkStatus
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    /// <summary>The write may have reached the billing system; settled by the next request that meets the row.</summary>
    public const string Unknown = "Unknown";
}

/// <summary>
/// Maps an eShopOnWeb identity user to its billing-system customer. The primary key (UserKey) is the
/// claim: a second concurrent claim for the same user is refused by the store.
/// </summary>
public class MaxioCustomerLink
{
    public string UserKey { get; set; } = string.Empty;
    /// <summary>Opaque, deterministic, non-PII customer reference sent to the billing system.</summary>
    public string Reference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string Status { get; set; } = LinkStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Claim for one (user, plan) subscription. The composite primary key is the claim.
/// </summary>
public class MaxioSubscriptionLink
{
    public string UserKey { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Unique reference sent as the subscription reference; used to reconcile unknown outcomes.</summary>
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string Status { get; set; } = LinkStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
