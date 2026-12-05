using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim and ledger of a studio booking. The primary key is built from the kind, the shopper and the
/// thing booked, so a second concurrent booking of the same place is refused by the store before it
/// reaches the studio.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string PendingState = "Pending";
    public const string BookedState = "Booked";
    public const string CancelledState = "Cancelled";

    public string BookingKey { get; set; } = string.Empty;
    public string UserKey { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    public string State { get; set; } = PendingState;
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Start of the booked class/session as site wall-clock time (no offset).</summary>
    public DateTime? StartLocal { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}
