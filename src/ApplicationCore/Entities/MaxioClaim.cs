using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write to Maxio is sent. The primary key is the claim key, so the store itself
/// refuses a second claim for the same operation.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = "InProgress";
    public string? MaxioId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
