using System;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Book a place in a class. The profile fields are only needed on the shopper's first booking.</summary>
public class BookClassRequest : StudioProfile
{
    public int ClassId { get; set; }
}

/// <summary>Book a one-to-one session. <c>StartTime</c> is an ISO-8601 date-time with its UTC offset.</summary>
public class BookAppointmentRequest : StudioProfile
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public int LocationId { get; set; }
    public long? StaffId { get; set; }
}

/// <summary>Front desk: place a shopper (their eShop user name) in a class.</summary>
public class AdminBookClassRequest : StudioProfile
{
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}
