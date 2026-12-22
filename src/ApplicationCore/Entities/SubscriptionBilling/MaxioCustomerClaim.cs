using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

/// <summary>
/// Duplicate-prevention claim for the Maxio customer-ensure write. One row per external
/// (eShopOnWeb) user; the primary key on <see cref="ExternalUserId"/> is what refuses a
/// second concurrent caller before it reaches the billing provider. The Maxio customer id
/// is recorded once the provider has accepted the create.
/// </summary>
public class MaxioCustomerClaim
{
    /// <summary>
    /// The eShopOnWeb user's identity as carried by the JWT (the username). Also used as the
    /// Maxio customer <c>reference</c>, which the provider enforces as unique.
    /// </summary>
    public string ExternalUserId { get; set; }

    /// <summary>The Maxio customer id, recorded once known.</summary>
    public int? MaxioCustomerId { get; set; }

    public DateTimeOffset ClaimedUtc { get; set; }
}