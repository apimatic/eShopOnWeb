using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>Maps an eShop user to its studio (Mindbody) client. The primary key doubles as the duplicate claim for client creation.</summary>
public class StudioClient
{
    public string UserId { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    /// <summary>Pending (claimed, creation not confirmed) or Active.</summary>
    public string State { get; set; } = StudioStates.Pending;
    public DateTimeOffset UpdatedUtc { get; set; }
}

/// <summary>A class or appointment booking made through this app. The primary key is the duplicate claim for the booking.</summary>
public class StudioBooking
{
    public string BookingKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    public long? ProviderBookingId { get; set; }
    public int? ClassId { get; set; }
    public long? StaffId { get; set; }
    public DateTime? LocalStart { get; set; }
    public DateTime? LocalEnd { get; set; }
    /// <summary>Pending, Booked or Cancelled.</summary>
    public string State { get; set; } = StudioStates.Pending;
    public DateTimeOffset UpdatedUtc { get; set; }
}

/// <summary>Claim for a cancellation; the primary key refuses a second concurrent cancel.</summary>
public class StudioCancelClaim
{
    public string BookingKey { get; set; } = string.Empty;
    /// <summary>Pending or Done.</summary>
    public string State { get; set; } = StudioStates.Pending;
    public DateTimeOffset UpdatedUtc { get; set; }
}

public static class StudioStates
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";
    public const string Done = "Done";
}
