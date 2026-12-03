using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// One row per studio booking (or cancellation tombstone). The primary key is the claim taken before
/// Mindbody is called, so a repeated or racing request is refused by the store and never reaches Mindbody.
/// </summary>
public class StudioBookingClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Cancelled = "Cancelled";

    public string Key { get; set; } = string.Empty;
    public string OwnerUserId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? BookingId { get; set; }
    public string? ResultJson { get; set; }
    /// <summary>Optimistic concurrency token for takeover of a stale claim.</summary>
    public int Version { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
