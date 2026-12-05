using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A shopper's booking in a class or one-to-one session. The composite primary key
/// (user, kind, target) is the claim taken before Mindbody is called, so a repeated request
/// can never reach Mindbody twice.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string PendingState = "Pending";
    public const string UnknownState = "Unknown";
    public const string ConfirmedState = "Confirmed";
    public const string CancellingState = "Cancelling";
    public const string CancelledState = "Cancelled";

    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    /// <summary>Class id, or "{sessionTypeId}:{start ticks UTC}" for a session.</summary>
    public string TargetKey { get; set; } = string.Empty;

    public string State { get; set; } = PendingState;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Real instants.</summary>
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public bool LateCancelled { get; set; }
    public DateTime UpdatedUtc { get; set; }
    /// <summary>Optimistic-concurrency token; replaced on every state change.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
}
