using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A shopper's booking in a class or one-to-one session. The primary key is derived from
/// (owner, kind, target), so a second claim for the same target is refused by the store.
/// </summary>
public class StudioBooking
{
    public const string CLASS = "Class";
    public const string APPOINTMENT = "Appointment";

    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public string Id { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string Kind { get; set; } = CLASS;
    public string State { get; set; } = PENDING;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public long? MindbodyId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }
}
