using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The primary key is the claim key, so the store refuses a second
/// concurrent claim for the same operation before the billing provider is called.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
