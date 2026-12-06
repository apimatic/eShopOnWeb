using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write. The primary key (ClaimKey) is refused by the store when a second
/// caller tries to claim the same write, so only one caller reaches Maxio.
/// </summary>
public class BillingClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
    public string? Detail { get; set; }
}
