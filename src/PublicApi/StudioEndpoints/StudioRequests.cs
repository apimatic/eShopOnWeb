using System;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Body of POST /api/studio/class-bookings.</summary>
public class BookClassBody : StudioRegistration
{
    public int? ClassId { get; set; }
}

/// <summary>Body of POST /api/studio/appointment-bookings.</summary>
public class BookAppointmentBody : StudioRegistration
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

/// <summary>Body of POST /api/studio/admin/class-bookings.</summary>
public class AdminBookClassBody
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}
