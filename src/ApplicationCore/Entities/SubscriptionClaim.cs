using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Application-owned claim used to make a Maxio write single-shot per caller operation.
/// The primary key is deterministic; the store rejects a second claim before any provider call.
/// </summary>
public class SubscriptionClaim
{
    public static class States
    {
        public const string Pending = "Pending";
        public const string Completed = "Completed";
        public const string Unknown = "Unknown";
    }

    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserKey { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string State { get; set; } = States.Pending;
    public int? ProviderCustomerId { get; set; }
    public int? ProviderSubscriptionId { get; set; }
    public string? SubscriptionReference { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? SubscriptionState { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public string? FailureDetail { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }
}
