using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a write to the billing provider, so a second concurrent
/// request for the same operation is refused by the store (primary key) before it reaches the provider.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
