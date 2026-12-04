using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write that must not run twice at once. The primary key is the claim key, so the
/// store itself refuses the second claim.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
