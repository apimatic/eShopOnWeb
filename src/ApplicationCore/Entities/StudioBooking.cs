using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A booking made through this application. The primary key is the claim (one live booking per client per
/// class / per client, session type and instant), inserted before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string Class = "class";
    public const string Appointment = "appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    /// <summary>The connection failed after Mindbody may have acted and the outcome could not be settled yet.</summary>
    public const string Unknown = "Unknown";

    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = Class;
    public string UserKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int ClassId { get; set; }
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    public long StaffId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    /// <summary>Mindbody visit id (class) or appointment id; the booking id handed to shoppers.</summary>
    public long? MindbodyBookingId { get; set; }
    public string State { get; set; } = Pending;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Optimistic concurrency token, incremented on every state change.</summary>
    public int Version { get; set; }
}
