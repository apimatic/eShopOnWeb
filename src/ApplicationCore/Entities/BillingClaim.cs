using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to the billing provider. The string key is the primary key, so
/// a second concurrent request for the same write is refused by the store.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = "InProgress";
    public string? ExternalId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
