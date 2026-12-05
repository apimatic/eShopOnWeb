using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Short-lived claim taken before a billing write is sent to Maxio. The primary key makes
/// a second concurrent attempt for the same write fail at the store.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
