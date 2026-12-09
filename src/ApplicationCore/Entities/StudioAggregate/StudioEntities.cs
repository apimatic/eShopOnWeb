using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>A shopper's studio (Mindbody) client. PK = normalised eShop user name, so it is created once.</summary>
public class StudioClient
{
    public string ShopperKey { get; set; } = string.Empty;
    public string NewId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string State { get; set; } = StudioStates.Creating;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>A booking claim. PK = deterministic hash of the booking's identity, so a repeated request meets the same row.</summary>
public class StudioBooking
{
    public string Id { get; set; } = string.Empty;
    public string ShopperKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty; // "class" | "appointment"
    public string State { get; set; } = StudioStates.Pending;
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>A cancellation claim. PK = booking id, so a second cancel meets the same row.</summary>
public class StudioCancellation
{
    public string BookingId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

public static class StudioStates
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";
    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";
}
