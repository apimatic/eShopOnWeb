using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public enum StudioClaimStatus
{
    InProgress = 0,
    Booked = 1,
    Released = 2,
    Unknown = 3,
}

/// <summary>
/// A claim on one booking, keyed by what the booking is for (client + class, or client +
/// session + start). It is inserted before Mindbody is called; the primary key refuses
/// a second concurrent request for the same booking.
/// </summary>
public class StudioBookingClaim
{
    public string Key { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty; // "class" | "appointment"
    public StudioClaimStatus Status { get; set; }
    public long? ProviderBookingId { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    /// <summary>Concurrency token: a claim can only be taken over by one caller.</summary>
    public int Version { get; set; }
}
