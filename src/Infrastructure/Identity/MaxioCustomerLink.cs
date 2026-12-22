using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Claim row mapping an app Identity user to their Maxio customer.
/// The primary key IS the Identity user id, so the store refuses a second claim for the same user
/// (a duplicate-key rejection the in-memory provider enforces, unlike a unique index) — this is what
/// stops a double-clicked Subscribe from creating two Maxio customers. The user id is also the
/// Maxio customer <c>reference</c>, the provider-side business key used to reconcile ambiguous
/// outcomes by re-reading with Customers.ReadCustomerByReference.
/// </summary>
public class MaxioCustomerLink
{
    /// <summary>ApplicationUser.Id — primary key; also the Maxio customer reference.</summary>
    public string UserId { get; set; } = null!;

    /// <summary>Maxio customer id; set once the claim reaches <see cref="MaxioClaimState.Done"/>.</summary>
    public int? MaxioCustomerId { get; set; }

    public MaxioClaimState State { get; set; } = MaxioClaimState.Pending;

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the row was last touched; a stale Pending row is taken over by a later caller.</summary>
    public DateTime UpdatedAtUtc { get; set; }
}