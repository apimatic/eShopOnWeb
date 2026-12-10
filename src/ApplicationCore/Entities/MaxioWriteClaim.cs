using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write is sent to the billing system. The primary key is the claim key,
/// so the store refuses a second claim for the same operation.
/// </summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
