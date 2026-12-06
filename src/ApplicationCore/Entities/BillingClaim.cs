using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key is the
/// claim key, so a second caller claiming the same key is refused by the store.
/// </summary>
public class BillingClaim
{
    public string Key { get; private set; } = string.Empty;
    /// <summary>The reference sent to Maxio (subscription reference) or the resulting Maxio id.</summary>
    public string? ExternalRef { get; set; }
    public DateTimeOffset ClaimedAt { get; private set; } = DateTimeOffset.UtcNow;

    private BillingClaim() { }

    public BillingClaim(string key, string? externalRef = null)
    {
        Key = key;
        ExternalRef = externalRef;
    }
}
