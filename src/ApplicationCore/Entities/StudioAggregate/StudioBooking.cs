using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public class StudioBooking
{
    public const string KindClass = "Class";
    public const string KindAppointment = "Appointment";

    public const string Claiming = "Claiming";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string ClaimKey { get; set; } = string.Empty;
    public string Status { get; set; } = Claiming;
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public bool Waitlisted { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>The claim written before any Mindbody write. Its primary key refuses the second claimant.</summary>
public class StudioBookingClaim
{
    public string Key { get; set; } = string.Empty;
    public string BookingId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
