using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>A booking this application made at Mindbody. (ClaimKey, Generation) is the claim that stops a second request reaching Mindbody.</summary>
public class StudioBooking
{
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";

    public string ClaimKey { get; set; } = string.Empty;
    public int Generation { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Class id, or session type id for an appointment.</summary>
    public int TargetId { get; set; }
    public long? ProviderBookingId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    /// <summary>Site-local calendar date (yyyy-MM-dd) used to narrow re-reads.</summary>
    public string LocalDate { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string Version { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
