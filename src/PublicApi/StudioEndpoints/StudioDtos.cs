using System;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ClassBookingRequest
{
    public int? ClassId { get; set; }
    /// <summary>The studio location the shopper chooses as home; needed with the first booking only.</summary>
    public int? HomeLocationId { get; set; }
    /// <summary>The details the studio asks of every new client; needed with the first booking only.</summary>
    public StudioProfile? Profile { get; set; }
}

public class AppointmentBookingRequest
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public int? HomeLocationId { get; set; }
    public StudioProfile? Profile { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}
