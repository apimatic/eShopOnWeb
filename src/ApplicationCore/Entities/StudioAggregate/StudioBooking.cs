using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A studio booking made through this app. The composite primary key (owner, kind, target) is the
/// claim that stops the same booking being sent to Mindbody twice.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "Class";
    public const string KindAppointment = "Appointment";

    public const string Claiming = "Claiming";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string OwnerKey { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string TargetKey { get; set; } = string.Empty;
    public Guid BookingId { get; set; } = Guid.NewGuid();
    public string State { get; set; } = Claiming;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? MindbodyVisitId { get; set; }
    public long? MindbodyAppointmentId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Site-local wall clock start of the booked class/appointment.</summary>
    public DateTime? StartLocal { get; set; }
    public DateTime ClaimedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Optimistic-concurrency token: regenerate on every update so two writers cannot both win.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
    public void Touch() => Version = Guid.NewGuid();
}
