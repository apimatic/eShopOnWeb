using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim taken before a booking is sent to the studio. Composite primary key
/// (IdentityKey, Kind, Target): the store refuses a second claim for the same booking.
/// </summary>
public class StudioBookingClaim
{
    public const string KindClass = "Class";
    public const string KindAppointment = "Appointment";
    /// <summary>Kinds of the tombstone left when a booking is cancelled, so a repeated cancel is answered as done.</summary>
    public const string KindCancelledClass = "CancelledClass";
    public const string KindCancelledAppointment = "CancelledAppt";
    public const string StateClaimed = "Claimed";
    public const string StateBooked = "Booked";

    public string IdentityKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public long? MindbodyBookingId { get; set; }
    public string State { get; set; } = StateClaimed;
    public string CorrelationId { get; set; } = string.Empty;
    public DateTime ClaimedUtc { get; set; }
}
