using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop user. The row is the claim: its primary key is the
/// user name, so the second creator's insert is refused by the store.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public string? NewId { get; set; }
    public int HomeLocationId { get; set; }
    public string Status { get; set; } = StudioClientStatus.Pending;
    public DateTime CreatedUtc { get; set; }
}

public static class StudioClientStatus
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";
}

/// <summary>A shopper's booking, with our own opaque public id.</summary>
public class StudioBooking
{
    public string Id { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string Kind { get; set; } = StudioBookingKind.Class;
    public string Status { get; set; } = StudioBookingStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string? ClaimKey { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public static class StudioBookingKind
{
    public const string Class = "Class";
    public const string Appointment = "Appointment";
}

public static class StudioBookingStatus
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
}

/// <summary>Insert-or-fail claim: the key is the intent (who asked for what), the primary key refuses a second one.</summary>
public class StudioBookingClaim
{
    public string Key { get; set; } = string.Empty;
    public string BookingId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
