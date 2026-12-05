using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client of one eShop identity. The row is the claim that makes the
/// client get created once: UserName is its primary key.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string READY = "Ready";

    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public string NewId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A booking claim: the primary key refuses a second claim for the same booking.</summary>
public class StudioBookingClaim
{
    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public string Kind { get; set; } = string.Empty;
    public long? MindbodyId { get; set; }
    public DateTimeOffset? StartUtc { get; set; }
    public DateTimeOffset? EndUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Ownership record of a booking made through this app; outlives a cancellation.</summary>
public class StudioBooking
{
    public const string CLASS = "class";
    public const string APPOINTMENT = "appointment";

    public string Kind { get; set; } = string.Empty;
    public long MindbodyId { get; set; }
    public string Owner { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int ClassId { get; set; }
    public bool Cancelled { get; set; }
}
