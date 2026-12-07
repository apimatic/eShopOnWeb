using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A booking this application placed with Mindbody. The Id is the id returned to the shopper.
/// </summary>
public class StudioBooking : IAggregateRoot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string StudioClientId { get; set; } = string.Empty;
    public string Kind { get; set; } = StudioBookingKinds.Class;
    public int TargetId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string ProviderBookingId { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string Status { get; set; } = StudioBookingStatuses.Booked;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public static class StudioBookingKinds
{
    public const string Class = "Class";
    public const string Appointment = "Appointment";
}

public static class StudioBookingStatuses
{
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";
}
