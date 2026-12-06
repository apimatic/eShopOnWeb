using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a Maxio write. The primary key is the claim key, so the store refuses a second claim.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public string? Reference { get; set; }
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
