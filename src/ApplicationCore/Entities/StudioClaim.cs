using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one logical write (booking, cancel, client creation). The key is the primary key, so
/// a second identical request cannot insert it and instead waits for the first request's result.
/// </summary>
public class StudioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    /// <summary>Pending or Done.</summary>
    public string State { get; set; } = "Pending";
    public Guid OwnerId { get; set; }
    public int ResultStatus { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
