using System;
using System.Collections.Generic;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioTime
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:sszzz";

    /// <summary>
    /// Mindbody sends class and availability times as the site's local clock with no offset. The clock part is
    /// kept and given the site zone's offset for that instant (daylight saving included).
    /// </summary>
    public static DateTimeOffset FromSiteLocal(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>
    /// A date-time for a Mindbody request. Mindbody reads the clock part as the site's local time and converts any
    /// offset to UTC first, so the site-local clock is sent with a zero offset (an offset of -08:00 shifts it by 8 h).
    /// </summary>
    public static DateTimeOffset Wire(DateTime siteLocalClock) =>
        new(DateTime.SpecifyKind(siteLocalClock, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public static string Iso(DateTimeOffset value) => value.ToString(Format, CultureInfo.InvariantCulture);
}

public class ClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : ClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : ClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 with offset, as returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    public string? ShopperUserName { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    long? StaffId, string? StaffName, int? SpotsLeft);

public record StudioClassListResponse(string From, string To, IReadOnlyList<StudioClassDto> Classes, bool Partial, int? NextOffset, int? Total);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListResponse(int SessionTypeId, string From, string To, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(string BookingId, string Kind, int? ClassId, int? SessionTypeId, string StartTime, string EndTime);

public record StudioCancelDto(string BookingId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? Active, bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Partial, int? NextOffset, int? Total);
