using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

/// <summary>
/// Duplicate-prevention claim and result record for one eShopOnWeb user's subscription to
/// one plan. The primary key is the deterministic Maxio subscription reference
/// (user-scoped + plan-scoped), so the store refuses a second claim for the same
/// (user, plan) even under concurrency.
/// </summary>
/// <remarks>
/// Lifecycle (see maxio-advanced-billing-plan.md, DUPLICATE CLAIMS): the row is written
/// BEFORE the CreateSubscription SDK call, settled with the provider's subscription id and
/// state afterwards, and deleted when the provider refuses the call so a corrected retry
/// can proceed. A settled row is also the reconciliation key for unknown outcomes:
/// FindSubscription re-reads by this same reference.
/// </remarks>
public class MaxioSubscriptionClaim
{
    /// <summary>
    /// Primary key. The deterministic Maxio subscription reference derived from the
    /// eShopOnWeb username and the plan handle
    /// (e.g. <c>eshop-{userKey}-{productHandle}</c>).
    /// </summary>
    public string Reference { get; set; } = null!;

    /// <summary>The eShopOnWeb username the claim belongs to (the JWT identity).</summary>
    public string UserName { get; set; } = null!;

    /// <summary>The plan (Maxio product) handle this subscription was claimed for.</summary>
    public string ProductHandle { get; set; } = null!;

    /// <summary>The Maxio customer id this subscription was created for.</summary>
    public int CustomerId { get; set; }

    /// <summary>
    /// The Maxio subscription id, recorded once the provider has confirmed the subscription.
    /// Null while the claim is unsettled (in flight or outcome unknown).
    /// </summary>
    public int? SubscriptionId { get; set; }

    /// <summary>The provider's subscription state (wire value) at last settlement.</summary>
    public string? State { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? UpdatedAtUtc { get; set; }
}