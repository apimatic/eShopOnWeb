using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

/// <summary>
/// Duplicate-prevention claim and result record for the Maxio customer that belongs to one
/// eShopOnWeb user. The primary key is the deterministic Maxio customer reference, so the
/// store refuses a second claim for the same user even under concurrency (a primary-key
/// violation is enforced by every EF Core provider, including the in-memory one).
/// </summary>
/// <remarks>
/// Lifecycle (see maxio-advanced-billing-plan.md, DUPLICATE CLAIMS): the row is written
/// BEFORE the CreateCustomer SDK call, updated with the provider's customer id afterwards,
/// and deleted when the provider refuses the call so a corrected retry can proceed.
/// Maxio remains the system of record; this row is the app-owned claim plus a cached id.
/// </remarks>
public class MaxioCustomerClaim
{
    /// <summary>
    /// Primary key. The deterministic Maxio customer reference derived from the eShopOnWeb
    /// username (e.g. <c>eshop-user-{sanitized}-{hash}</c>).
    /// </summary>
    public string Reference { get; set; } = null!;

    /// <summary>The eShopOnWeb username the claim belongs to (the JWT identity).</summary>
    public string UserName { get; set; } = null!;

    /// <summary>Email sent to Maxio for this customer (the eShopOnWeb username in this app).</summary>
    public string Email { get; set; } = null!;

    public string FirstName { get; set; } = null!;

    public string LastName { get; set; } = null!;

    /// <summary>
    /// The Maxio customer id, recorded once the provider has confirmed the customer
    /// (created or found by reference). Null while the claim is unsettled.
    /// </summary>
    public int? CustomerId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? UpdatedAtUtc { get; set; }
}