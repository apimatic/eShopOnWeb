using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.Billing;

/// <summary>
/// A short-lived claim taken before a billing write is sent to Maxio. The primary key
/// refuses a second concurrent claim for the same operation.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}
