using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on, and the record of, one studio booking. The primary key is a deterministic claim key,
/// so a second request for the same booking is refused by the store before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string PendingStatus = "Pending";
    public const string BookedStatus = "Booked";
    public const string CancellingStatus = "Cancelling";
    public const string CancelledStatus = "Cancelled";

    public string ClaimKey { get; set; } = string.Empty;
    public Guid BookingId { get; set; }
    public string Kind { get; set; } = ClassKind;
    public string ShopperUserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Class id (class bookings) or appointment id (appointment bookings, once known).</summary>
    public long? MindbodyReferenceId { get; set; }
    public int? ClassId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTime? StartUtc { get; set; }
    public string Status { get; set; } = PendingStatus;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    /// <summary>Concurrency token: every status transition changes it, so two racing transitions cannot both win.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
}
