using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write is sent to the billing system. The primary key makes the
/// store refuse a second caller that claims the same operation.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public string? ExternalId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
