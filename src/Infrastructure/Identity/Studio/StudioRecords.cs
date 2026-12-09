using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Studio;

public static class StudioClientStates
{
    public const string Creating = "Creating";
    public const string Created = "Created";
}

public static class StudioBookingStates
{
    public const string Booking = "Booking";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    /// <summary>The provider call's outcome is not known yet; settled by re-reading the provider.</summary>
    public const string Unknown = "Unknown";
}

/// <summary>One studio (Mindbody) client per eShop user; the primary key is the claim that makes creation happen once.</summary>
public class StudioClientRecord
{
    [Key, MaxLength(256)]
    public string UserKey { get; set; } = "";
    [MaxLength(16)]
    public string State { get; set; } = StudioClientStates.Creating;
    [MaxLength(200)]
    public string FirstName { get; set; } = "";
    [MaxLength(200)]
    public string LastName { get; set; } = "";
    [MaxLength(256)]
    public string? Email { get; set; }
    public int HomeLocationId { get; set; }
    [MaxLength(64)]
    public string? MindbodyClientId { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>A place in a class or a session. The primary key is deterministic, so a repeated request meets the same row.</summary>
public class StudioBookingRecord
{
    [Key, MaxLength(64)]
    public string BookingId { get; set; } = "";
    [MaxLength(16)]
    public string Kind { get; set; } = "";
    [MaxLength(256)]
    public string UserKey { get; set; } = "";
    // A concurrency token: of two callers changing the state at once, only one save succeeds.
    [MaxLength(16), ConcurrencyCheck]
    public string State { get; set; } = StudioBookingStates.Booking;
    [MaxLength(64)]
    public string MindbodyClientId { get; set; } = "";
    public int? ClassId { get; set; }
    public long? AppointmentId { get; set; }
    public long? VisitId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
