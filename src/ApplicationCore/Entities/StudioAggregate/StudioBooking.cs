using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The booking ledger. The primary key is the claim made before the studio is called, so a repeated request
/// is refused by the store instead of reaching the studio twice.
/// </summary>
public class StudioBooking
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Unknown = "Unknown";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public string Key { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    public int TargetId { get; set; }
    public long? MindbodyBookingId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string State { get; set; } = Pending;
    public int Version { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
