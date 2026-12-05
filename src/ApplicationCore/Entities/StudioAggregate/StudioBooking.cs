using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Claim and result of one booking. Key: (UserName, Kind, TargetKey), so a repeated booking
/// of the same class / session is refused by the store.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "Class";
    public const string KindAppointment = "Appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    /// <summary>Class: the class id. Appointment: "{sessionTypeId}:{staffId}:{locationId}:{startUtc}".</summary>
    public string TargetKey { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    /// <summary>Mindbody visit id (class) or appointment id (appointment); null until booked.</summary>
    public long? MindbodyBookingId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public DateTime StartUtc { get; set; }
    public DateTime ClaimedUtc { get; set; }
    public int Version { get; set; }
}
