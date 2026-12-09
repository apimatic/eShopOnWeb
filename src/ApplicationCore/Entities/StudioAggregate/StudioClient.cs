using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (JWT name) to its Mindbody client. The primary key doubles as the claim
/// that makes "create the client once" safe under concurrent first bookings.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    /// <summary>False while the creating request is still talking to Mindbody.</summary>
    public bool Ready { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>A class visit or appointment this app booked, with its owner.</summary>
public class StudioBooking
{
    public string Kind { get; set; } = string.Empty; // "class" | "appointment"
    public long MindbodyId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    /// <summary>The claim that made this booking once; released on cancel so the shopper can book again.</summary>
    public string ClaimKey { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public DateTime? CancelledUtc { get; set; }
}

/// <summary>Insert-or-fail claim; the recorded result is what a duplicate request returns.</summary>
public class StudioClaim
{
    public string Key { get; set; } = string.Empty;
    public bool Done { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
}
