using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one booking, made before the studio is called. The primary key is the claim key,
/// so a second request for the same booking is refused by the store.
/// </summary>
public class StudioBookingClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Cancelled = "Cancelled";

    public string Key { get; set; } = string.Empty;
    public string IdentityName { get; set; } = string.Empty;
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    /// <summary>Visit id (class) or appointment id (appointment) once the studio answered.</summary>
    public long? MindbodyId { get; set; }
    public int Attempt { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}
