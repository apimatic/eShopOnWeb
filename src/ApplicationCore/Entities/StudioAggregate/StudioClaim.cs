using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioClaimState
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Released = "Released";
    public const string Unknown = "Unknown";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
}

public static class StudioClaimKind
{
    public const string Client = "client";
    public const string Class = "class";
    public const string Appointment = "appt";
}

/// <summary>
/// A claim on one studio write (create a studio client, book a class, book an appointment).
/// The primary key (<see cref="Key"/>) is what refuses a second concurrent request for the same thing;
/// <see cref="Version"/> is the concurrency token that makes every state change (take over, cancel) atomic.
/// </summary>
public class StudioClaim
{
    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = StudioClaimState.Pending;
    public int Version { get; set; }
    public DateTimeOffset LeaseUntilUtc { get; set; }

    /// <summary>The eShop user (normalized name) the claim belongs to.</summary>
    public string OwnerUserKey { get; set; } = string.Empty;

    /// <summary>The id shoppers see as <c>bookingId</c>.</summary>
    public string PublicId { get; set; } = Guid.NewGuid().ToString("N");

    public string? MindbodyClientId { get; set; }
    public int? ClassId { get; set; }
    public long? MindbodyVisitId { get; set; }
    public long? MindbodyAppointmentId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartUtc { get; set; }
    public DateTimeOffset? EndUtc { get; set; }
}
