using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim taken before a write is sent to Maxio. The composite primary key makes the store
/// refuse a second claim on the same (Scope, Key) while the first is in flight.
/// </summary>
public class MaxioWriteClaim
{
    public string Scope { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string ClaimId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
