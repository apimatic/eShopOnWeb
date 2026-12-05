using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write, taken before the provider is called. The primary key is
/// refused for a second claimant, so two concurrent callers never both reach the provider.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
