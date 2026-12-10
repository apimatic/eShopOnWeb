using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioClaimStatus
{
    public const string Pending = "Pending";
    public const string Active = "Active";   // StudioClient created / StudioBooking booked / StudioCancellation completed
}

/// <summary>
/// The studio client (Mindbody) created once for an eShop identity. The primary key is the claim:
/// a second claim for the same identity is refused by the store.
/// </summary>
public class StudioClient
{
    public string UserKey { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public string? MindbodyClientId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>
/// A booking made through this app. The composite primary key is the claim, taken before Mindbody is called.
/// Kind is "class" or "appt"; Reference is the class id, or sessionTypeId:startUtcTicks for an appointment.
/// </summary>
public class StudioBooking
{
    public string UserKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public long? BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>A cancellation in progress or completed. The composite primary key (Kind, BookingId) is the claim.</summary>
public class StudioCancellation
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string UserKey { get; set; } = string.Empty;
    public string Status { get; set; } = StudioClaimStatus.Pending;
    public DateTimeOffset CreatedUtc { get; set; }
}
