using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A studio booking made through this application. The composite primary key (Owner, Kind, Key) is the claim
/// that stops the same booking being sent to Mindbody twice.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string Owner { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    /// <summary>Class id for classes; "sessionTypeId:startUtc" for appointments.</summary>
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    /// <summary>Mindbody visit id (class) or appointment id (appointment).</summary>
    public long? MindbodyId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
