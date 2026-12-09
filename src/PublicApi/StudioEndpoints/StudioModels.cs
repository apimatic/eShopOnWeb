using System;
using System.Collections.Generic;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Details the studio asks of every new client; sent with a shopper's first booking.</summary>
public class StudioClientProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

public class BookClassRequest : StudioClientProfile
{
    public int? ClassId { get; set; }
    public bool? Waitlist { get; set; }
}

public class BookAppointmentRequest : StudioClientProfile
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop identity (user name).</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
    public bool? Waitlist { get; set; }
    /// <summary>Only needed when the shopper is not yet a studio client.</summary>
    public StudioClientProfile? Client { get; set; }
}

public record StudioClassDto(
    int Id, string Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    string? Instructor, int? SpotsLeft, bool IsFull, bool IsWaitlistAvailable);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioTrainerDto(
    long Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode,
    string? Country, bool? IsAppointmentInstructor, bool? IsClassTeacher, string? Bio, string? ImageUrl);

public record StudioBookingDto(long BookingId, string Kind, string Status, bool ClientCreated, string? StartTime, string? EndTime, bool OnWaitlist);

public static class StudioTime
{
    /// <summary>ISO-8601 date-time with its UTC offset, e.g. 2026-12-10T09:00:00-08:00.</summary>
    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
