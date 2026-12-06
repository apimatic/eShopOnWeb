using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a billing write is sent to Maxio. The primary key
/// (<see cref="ClaimKey"/>) makes the store refuse a second concurrent claim for the same operation.
/// </summary>
public class BillingClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
