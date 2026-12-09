using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Claim for one booking write. Key = (client, kind, target); written before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string Class = "Class";
    public const string Appointment = "Appointment";

    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Unknown = "Unknown";

    public string ClientKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? BookingId { get; set; }
    public string? DetailJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
