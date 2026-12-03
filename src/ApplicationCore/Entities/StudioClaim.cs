using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one studio write (client creation, booking, cancellation). The primary key is the
/// claim: a second request for the same thing cannot insert it, so it never reaches Mindbody.
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Unknown = "Unknown";

    public string Key { get; set; } = string.Empty;
    public string Shopper { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    /// <summary>Changes on every (re)claim; the concurrency token that lets exactly one caller take over a stale claim.</summary>
    public Guid ClaimId { get; set; } = Guid.NewGuid();
    public string? ResultJson { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
