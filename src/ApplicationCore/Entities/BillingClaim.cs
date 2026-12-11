using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio, so a second caller doing the same
/// operation is refused by the store (composite primary key) before it reaches the provider.
/// </summary>
public class BillingClaim
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
    /// <summary>The reference sent to Maxio with the write, used to settle an unknown outcome.</summary>
    public string? Reference { get; set; }
}
