using System;

namespace Microsoft.eShopWeb.Infrastructure.Studio;

/// <summary>The studio (Mindbody) client of an eShop user. The primary key is the claim that keeps a client from being created twice.</summary>
public class StudioClient
{
    public string UserKey { get; set; } = string.Empty;
    public string Status { get; set; } = StudioStates.Creating;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime LeaseUntilUtc { get; set; }
}

/// <summary>A class or appointment booking. The composite primary key is the claim that keeps a booking from being sent twice.</summary>
public class StudioBooking
{
    public string OwnerUserKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;      // "class" | "appointment"
    public string Target { get; set; } = string.Empty;    // class id, or sessionTypeId:startTicksUtc
    public int Generation { get; set; } = 1;
    public string State { get; set; } = StudioStates.Pending;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? MindbodyBookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTime LeaseUntilUtc { get; set; }
}

/// <summary>A cancellation in flight or done. The primary key is the claim that keeps a cancel from being sent twice.</summary>
public class StudioCancellation
{
    public string Kind { get; set; } = string.Empty;
    public long MindbodyBookingId { get; set; }
    public string State { get; set; } = StudioStates.Cancelling;
    public DateTime LeaseUntilUtc { get; set; }
}

public static class StudioStates
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Unknown = "Unknown";
    public const string Cancelled = "Cancelled";
    public const string Cancelling = "Cancelling";
}
