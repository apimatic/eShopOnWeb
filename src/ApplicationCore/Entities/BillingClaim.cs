using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a billing write is sent to the billing provider.
/// The primary key (Key) makes the store refuse a second concurrent claim for the same write.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
