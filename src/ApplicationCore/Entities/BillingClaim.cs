using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The primary key is the claim key, so the store itself
/// refuses a second claimant; the row is removed once the Maxio call has settled.
/// </summary>
public class BillingClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
