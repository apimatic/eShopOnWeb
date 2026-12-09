using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim on a billing write. The primary key (<see cref="Key"/>) is what refuses a second
/// concurrent caller; the claim is released when the write settles, and a stale one expires.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
