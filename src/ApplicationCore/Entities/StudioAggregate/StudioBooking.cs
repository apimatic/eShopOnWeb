using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioBookingKind
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}

/// <summary>
/// Claim for a booking. The primary key is derived from what is being booked
/// (client, kind, class id or session/staff/start), so the same booking cannot be claimed twice.
/// </summary>
public class StudioBooking
{
    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string Kind { get; set; } = StudioBookingKind.Class;
    /// <summary>Class id for a class booking.</summary>
    public int? ClassId { get; set; }
    /// <summary>The Mindbody booking id (visit id or appointment id) once known.</summary>
    public long? BookingId { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public string State { get; set; } = StudioClaimState.Pending;
    public string Source { get; set; } = "shopper";
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public int Attempt { get; set; }
}

/// <summary>
/// Tombstone/claim for a cancellation, keyed by (kind, booking id). A repeated cancel finds it
/// and is answered as success.
/// </summary>
public class StudioCancellation
{
    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = StudioClaimState.Pending;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public int Attempt { get; set; }
}
