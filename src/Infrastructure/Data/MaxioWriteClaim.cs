using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A short-lived claim taken before a write to Maxio. The primary key is the claim key, so a second
/// claim for the same operation is refused by the store, before the second caller reaches Maxio.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
