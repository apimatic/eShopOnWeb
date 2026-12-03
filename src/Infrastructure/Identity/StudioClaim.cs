using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A claim on one studio write (client creation, a booking, a cancellation). The composite primary key
/// (Kind, ClaimKey) is what refuses a second concurrent request for the same thing; the settled result is
/// kept so the second request can answer with the first one's result.
/// </summary>
public class StudioClaim
{
    public const string KindClient = "client";
    public const string KindClassBooking = "class-booking";
    public const string KindAppointmentBooking = "appointment-booking";
    public const string KindClassCancel = "class-cancel";
    public const string KindAppointmentCancel = "appointment-cancel";

    public const string Pending = "Pending";
    public const string Done = "Done";

    public string Kind { get; set; } = string.Empty;
    public string ClaimKey { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public long? MindbodyBookingId { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
