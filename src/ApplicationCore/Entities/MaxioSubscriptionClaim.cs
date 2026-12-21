using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Application-owned claim that makes a Maxio write idempotent and records the
/// eShopOnWeb user to Maxio subscription mapping. The primary key is the claim key,
/// so the store rejects a second claim before a second call reaches Maxio.
/// </summary>
public class MaxioSubscriptionClaim
{
    public const string KindCustomer = "customer";
    public const string KindSubscription = "subscription";

    public const string StatusPending = "pending";
    public const string StatusActive = "active";
    public const string StatusUnknown = "unknown";
    public const string StatusReleased = "released";

    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string ProviderReference { get; set; } = string.Empty;
    public string Status { get; set; } = StatusPending;

    public int? CustomerId { get; set; }
    public int? SubscriptionId { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public string? LastError { get; set; }
}
