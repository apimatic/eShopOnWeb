using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one booking: (user, kind, target). Inserted before Mindbody is called so that a repeated request is
/// stopped by the primary key instead of reaching Mindbody a second time.
/// </summary>
public class StudioBookingClaim
{
    public const string PENDING = "Pending";
    public const string BOOKED = "Booked";
    public const string CANCELLED = "Cancelled";

    public const string KIND_CLASS = "class";
    public const string KIND_APPOINTMENT = "appointment";

    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public long? MindbodyBookingId { get; set; }
    public string? OwnerClientId { get; set; }
    public string? DetailsJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
