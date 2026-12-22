using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Claim written before a Maxio CreateSubscription call, keyed by the
/// app-generated subscription reference (deterministic per user + plan handle).
/// The primary key is the claim: a second Subscribe for the same user and plan
/// conflicts here instead of reaching the provider twice. The provider's
/// subscription id and state are recorded on the row once creation is confirmed,
/// and the row is released when the provider definitively refuses the call.
/// </summary>
public class MaxioSubscriptionClaim : IAggregateRoot
{
    /// <summary>
    /// App-generated reference for the Maxio subscription (deterministic from
    /// user id + plan handle). Primary key; also the reconciliation key for
    /// settling an ambiguous CreateSubscription via FindSubscription.
    /// </summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>
    /// eShopOnWeb user id (JWT name claim / user name).
    /// </summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>
    /// Handle of the Maxio product (plan) being subscribed to.
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>
    /// The Maxio subscription id, recorded once creation is confirmed.
    /// Null while the creation is claimed-but-not-yet-confirmed.
    /// </summary>
    public int? MaxioSubscriptionId { get; set; }

    /// <summary>
    /// Maxio subscription state wire value recorded at confirmation time.
    /// </summary>
    public string? State { get; set; }

    public DateTime CreatedUtc { get; set; }
}