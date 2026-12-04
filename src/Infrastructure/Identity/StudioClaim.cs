using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A claim on one studio write, taken before Mindbody is called. The key is the primary key, so a second
/// request for the same thing is refused by the store and answered with the first one's recorded result.
/// </summary>
public class StudioClaim
{
    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = StudioClaimStates.Pending;
    public string? BookingId { get; set; }
    public int StatusCode { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public static class StudioClaimStates
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    /// <summary>A booking that was cancelled; frees the booking key for a later re-booking generation.</summary>
    public const string Cancelled = "Cancelled";
}

public static class StudioClaimKinds
{
    public const string ClassBooking = "ClassBooking";
    public const string AppointmentBooking = "AppointmentBooking";
    public const string ClassCancel = "ClassCancel";
    public const string AppointmentCancel = "AppointmentCancel";
}
