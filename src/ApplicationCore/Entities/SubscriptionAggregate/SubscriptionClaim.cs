using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A duplicate-prevention claim on (user, plan) written BEFORE any billing-provider call, so a
/// double-click can never reach the provider twice for the same subscribe request. The composite
/// primary key is the refusal mechanism: the store rejects the second claim.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    /// <summary>Deterministic key derived from the caller's identity (JWT username).</summary>
    public string UserKey { get; set; } = string.Empty;

    /// <summary>Handle of the plan the subscribe request targets.</summary>
    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>Lifecycle state of the claim.</summary>
    public SubscriptionClaimStatus Status { get; set; }

    /// <summary>Billing-system subscription id, recorded once the subscribe request settles.</summary>
    public int? SubscriptionId { get; set; }

    /// <summary>When the claim was taken.</summary>
    public DateTimeOffset CreatedAtUtc { get; set; }
}