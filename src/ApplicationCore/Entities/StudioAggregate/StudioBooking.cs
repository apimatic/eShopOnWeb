using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A booking made through this application. The composite primary key
/// (ClientKey, Kind, TargetKey, Generation) is the claim written before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "Class";
    public const string AppointmentKind = "Appointment";

    public const string PendingState = "Pending";
    public const string BookedState = "Booked";
    public const string UnknownState = "Unknown";
    public const string CancelledState = "Cancelled";

    public string ClientKey { get; set; } = string.Empty;
    public string Kind { get; set; } = ClassKind;
    public string TargetKey { get; set; } = string.Empty;
    public int Generation { get; set; }

    /// <summary>The identifier the shopper sees.</summary>
    public Guid BookingId { get; set; }
    public string State { get; set; } = PendingState;
    public string MindbodyClientId { get; set; } = string.Empty;

    /// <summary>Class id, or session type id for an appointment.</summary>
    public int ClassId { get; set; }
    public int SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }

    /// <summary>Mindbody visit id (class) or appointment id (appointment).</summary>
    public long? MindbodyId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Claim for a cancel; the primary key stops a second cancel reaching Mindbody.</summary>
public class StudioBookingCancellation
{
    public const string PendingState = "Pending";
    public const string DoneState = "Done";

    public Guid BookingId { get; set; }
    public string State { get; set; } = PendingState;
    public DateTimeOffset CreatedAt { get; set; }
}
