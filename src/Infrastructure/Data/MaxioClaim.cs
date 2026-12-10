using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key makes the store refuse a
/// second claim for the same operation, so a duplicate request never reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string? Value { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
