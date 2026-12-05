using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A booking claim. The composite primary key (username, kind, reference) is what refuses the second
/// identical request before it reaches Mindbody.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";

    public string Username { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    /// <summary>class id, or "sessionTypeId@startUtcTicks" for an appointment.</summary>
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public long? MindbodyBookingId { get; set; }
    public Guid ClaimId { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
    /// <summary>The answer given for a completed booking (JSON), replayed when the app repeats the request.</summary>
    public string? Result { get; set; }
}
