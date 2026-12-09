using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>The studio (Mindbody) client created for an eShop user. The primary key is the claim:
/// a second insert for the same user is refused by the store.</summary>
public class StudioClientLink
{
    public string UserId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    /// <summary>False while the Mindbody AddClient call is (or may still be) in flight.</summary>
    public bool Completed { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Claim taken before a booking is sent to Mindbody; the key identifies what is being booked.</summary>
public class StudioBookingClaim
{
    public string Key { get; set; } = string.Empty;
    /// <summary>False while the Mindbody call is (or may still be) in flight.</summary>
    public bool Completed { get; set; }
    public long? BookingId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A booking this application made, owned by an eShop user. Kind is "class" or "appointment".</summary>
public class StudioBooking
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string OwnerUserId { get; set; } = string.Empty;
    public string ClaimKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public bool Cancelled { get; set; }
}

/// <summary>Claim taken before a cancellation is sent to Mindbody.</summary>
public class StudioCancelClaim
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
