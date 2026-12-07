using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioBookingKind
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}

public enum StudioBookingState
{
    Pending = 0,
    Confirmed = 1,
    Cancelling = 2,
    Cancelled = 3
}

/// <summary>
/// A booking claim. The composite key (user, kind, target) is what rejects a resent or parallel
/// booking of the same place before Mindbody is called. <see cref="Version"/> is a concurrency
/// token so state transitions are won by exactly one caller.
/// </summary>
public class StudioBooking
{
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public StudioBookingState State { get; set; }
    public long? MindbodyBookingId { get; set; }
    public int? MindbodyClassId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public Guid Version { get; set; }
}
