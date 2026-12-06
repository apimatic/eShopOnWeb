using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's booking in Mindbody. The primary key (shopper, kind, target, generation) is the claim
/// that stops a repeated request from booking twice; the generation grows after each cancellation.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Cancelled = "Cancelled";

    public string Username { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    /// <summary>Class id, or "{sessionTypeId}@{start in UTC}" for appointments.</summary>
    public string Target { get; set; } = string.Empty;
    public int Generation { get; set; } = 1;
    public string State { get; set; } = Pending;
    public long? BookingId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
}
