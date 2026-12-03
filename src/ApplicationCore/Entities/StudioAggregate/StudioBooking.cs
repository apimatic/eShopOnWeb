namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on a booking, and afterwards the app's record of it (the ownership check for cancels).
/// The key is deterministic (what the booking is for), so a second request for the same booking is refused
/// by the primary key.
/// </summary>
public class StudioBooking
{
    public const string BOOKING = "Booking";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public const string CLASS = "class";
    public const string APPOINTMENT = "appointment";

    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = CLASS;
    public string State { get; set; } = BOOKING;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public System.DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The id handed to the app: the Mindbody visit id (class) or appointment id.</summary>
    public long? BookingId => Kind == CLASS ? VisitId : AppointmentId;
}
