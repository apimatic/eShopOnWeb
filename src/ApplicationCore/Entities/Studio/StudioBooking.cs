using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>A booking this application made at Mindbody, kept so a shopper can only cancel their own.</summary>
public class StudioBooking
{
    public string Kind { get; set; } = string.Empty; // "class" | "appointment"
    public long BookingId { get; set; }              // Mindbody visit id / appointment id
    public string OwnerUserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public bool Cancelled { get; set; }

    /// <summary>Claim key of the booking request; released on cancel so the same booking can be made again.</summary>
    public string ClaimKey { get; set; } = string.Empty;
}
