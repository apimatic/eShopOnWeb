using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>An eShop user's studio (Mindbody) client. PK = username, so the first claim wins.</summary>
public class StudioClientLink
{
    public const string Claimed = "Claimed";
    public const string Created = "Created";

    public string Username { get; set; } = string.Empty;
    /// <summary>The reference sent to the studio as the new client's id (NewId).</summary>
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = Claimed;
    public string? MindbodyClientId { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>A booking made through the app. PK = (Username, Kind, TargetKey): one claim per target.</summary>
public class StudioBooking
{
    public const string KindClass = "class";
    public const string KindAppointment = "appt";
    public const string Claimed = "Claimed";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";

    public string Username { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string State { get; set; } = Claimed;
    public string Reference { get; set; } = string.Empty;
    public long? BookingId { get; set; }
    public string? ClientId { get; set; }
    public int? ClassId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>A cancellation claim. PK = (Kind, BookingId).</summary>
public class StudioCancellation
{
    public const string Claimed = "Claimed";
    public const string Done = "Done";

    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string State { get; set; } = Claimed;
    public DateTime CreatedUtc { get; set; }
}
