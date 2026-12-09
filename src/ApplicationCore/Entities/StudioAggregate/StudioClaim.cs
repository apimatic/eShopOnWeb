using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one studio write (booking or cancellation). The primary key is derived from who asked
/// for what, so identical requests share one claim. Completed booking claims double as the booking
/// record used to check ownership on cancel.
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public string OwnerIdentity { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public long? ProviderBookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public bool Waitlisted { get; set; }
    public bool Cancelled { get; set; }
    public string? Detail { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
