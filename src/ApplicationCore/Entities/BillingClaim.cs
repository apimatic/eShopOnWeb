using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key makes the store refuse a second
/// concurrent claim for the same write.
/// </summary>
public class BillingClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
