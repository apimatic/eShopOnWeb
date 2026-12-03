using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A shopper's booking, and the claim that keeps a retried request from booking twice.
/// Primary key: (ShopperUserName, Kind, ResourceKey, Generation).
/// </summary>
public class StudioBooking
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public string ShopperUserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string ResourceKey { get; set; } = string.Empty;
    public int Generation { get; set; }

    public string Status { get; set; } = Pending;
    public long? ProviderBookingId { get; set; }
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string PartnerExternalId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>At most one cancellation per booking generation.</summary>
public class StudioCancellation
{
    public const string Pending = "Pending";
    public const string Cancelled = "Cancelled";

    public string ShopperUserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string ResourceKey { get; set; } = string.Empty;
    public int Generation { get; set; }
    public string Status { get; set; } = Pending;
    public DateTime CreatedUtc { get; set; }
}
