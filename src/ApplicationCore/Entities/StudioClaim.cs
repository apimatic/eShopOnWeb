using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one studio write (a booking or a cancellation). The primary key is refused for a
/// second claimant, so a request that is sent twice reaches the studio once.
/// </summary>
public class StudioClaim
{
    public const string PENDING = "Pending";
    public const string DONE = "Done";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    /// <summary>The result of the first request, as JSON, once it is Done.</summary>
    public string? Result { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
