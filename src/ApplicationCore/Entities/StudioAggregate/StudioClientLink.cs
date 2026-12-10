using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Claim that an eShop identity has (or is getting) exactly one studio client in Mindbody.
/// The primary key (the caller key) is what refuses a second concurrent or repeated claim.
/// </summary>
public class StudioClientLink
{
    public string CallerKey { get; set; } = string.Empty;
    /// <summary>Client id sent to Mindbody as NewId; deterministic from the caller key.</summary>
    public string MindbodyClientId { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Pending;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// Claim on one booking (a class or an appointment start) for one studio client. The key refuses a second claim
/// for the same client and target while an earlier generation is not cancelled.
/// </summary>
public class StudioBookingClaim
{
    public string ClientKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public int Generation { get; set; }
    public string State { get; set; } = StudioStates.Pending;
    public long? MindbodyBookingId { get; set; }
    /// <summary>Sent as PartnerExternalId for appointments; used to find the booking again after an unknown outcome.</summary>
    public string ExternalId { get; set; } = string.Empty;
    public DateTime RequestedUtc { get; set; }
}

/// <summary>Claim on the cancellation of one Mindbody booking; the key refuses a second cancel.</summary>
public class StudioCancelClaim
{
    public string Kind { get; set; } = string.Empty;
    public long MindbodyBookingId { get; set; }
    public string State { get; set; } = StudioStates.Pending;
    public DateTime RequestedUtc { get; set; }
}

public static class StudioStates
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";
}

public static class StudioKinds
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}
