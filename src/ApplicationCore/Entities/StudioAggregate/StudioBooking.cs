using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioBookingKind
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}

public static class StudioBookingState
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";
}

/// <summary>
/// One shopper's booking of one target (class or appointment slot). The composite primary key is
/// the claim that stops a second request for the same booking.
/// </summary>
public class StudioBooking
{
    public string IdentityKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string State { get; set; } = StudioBookingState.Pending;
    public long? MindbodyBookingId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? MindbodyClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string? Description { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
