using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// Claim for one booking write. The primary key (BookingKey) refuses a second concurrent booking of the
/// same shopper into the same class / session time.
/// </summary>
public class StudioBookingClaim
{
    public const string BOOKING = "Booking";
    public const string BOOKED = "Booked";

    public string BookingKey { get; set; } = string.Empty;
    public string State { get; set; } = BOOKING;
    public string OwnerShopperId { get; set; } = string.Empty;
    /// <summary>"class" or "appt".</summary>
    public string Kind { get; set; } = string.Empty;
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public int? StaffId { get; set; }
    public int? LocationId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime ClaimedUtc { get; set; }
}
