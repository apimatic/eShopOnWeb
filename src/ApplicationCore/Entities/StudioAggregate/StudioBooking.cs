using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's booking in a class or an appointment. The primary key (BuyerId, Kind, TargetKey, Generation)
/// is the claim: a second request for the same booking inserts the same key and is refused by the store.
/// A cancelled booking keeps its row; booking the same target again claims the next Generation.
/// </summary>
public class StudioBooking
{
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>Class id, or sessionTypeId:locationId:start for an appointment.</summary>
    public string TargetKey { get; set; } = string.Empty;
    public int Generation { get; set; }
    /// <summary>Pending, Booked or Cancelled.</summary>
    public string State { get; set; } = StudioBookingState.Pending;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Mindbody visit id (class) or appointment id (appointment).</summary>
    public long? ProviderBookingId { get; set; }
    /// <summary>Mindbody class id (class bookings).</summary>
    public int? ClassId { get; set; }
    public string? ClaimId { get; set; }
    public DateTime StartLocal { get; set; }
    public DateTime EndLocal { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioBookingState
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";
}

public static class StudioBookingKind
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}
