using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Application-owned concurrency claim guarding the two provider writes the subscribe
/// flow can trigger twice (CreateCustomer, CreateSubscription). The single string
/// <see cref="ClaimKey"/> is the entity's primary key: primary-key uniqueness is the
/// refusal mechanism, because a primary key is refused by every EF Core provider (the
/// in-memory test store included) while a unique index may not be.
/// <para>
/// Lifecycle: claim (insert before the SDK call) → SDK call → record the result
/// (update State/ProviderId). The claim row is deleted when the provider refuses the call,
/// so a transient failure does not leave a stale claim behind.
/// </para>
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    public const string ClaimedState = "claimed";
    public const string CompletedState = "completed";

    /// <summary>Primary key. "customer:{reference}" or "subscription:{username}:{planHandle}".</summary>
    public string ClaimKey { get; set; }

    /// <summary>The eShopOnWeb username (JWT name claim) that triggered the claim.</summary>
    public string OwnerUsername { get; set; }

    /// <summary>The app-generated provider reference this claim owns (reconciliation handle).</summary>
    public string? Reference { get; set; }

    /// <summary>ClaimedState while the provider call is in flight; CompletedState once recorded.</summary>
    public string State { get; set; }

    /// <summary>The provider's numeric id for the created entity, once known.</summary>
    public int? ProviderId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}