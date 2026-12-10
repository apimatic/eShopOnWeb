using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a billing write is sent to Maxio. The primary key on <see cref="Key"/>
/// refuses a second concurrent claim for the same operation.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
