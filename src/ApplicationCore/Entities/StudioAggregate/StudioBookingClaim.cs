using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one booking (shopper + kind + target). The composite primary key makes the store refuse a
/// second claim for the same booking, so a retried request cannot book twice.
/// </summary>
public class StudioBookingClaim
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyBookingId { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
