using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Details the studio asks of every new client. Required on a shopper's first booking only; ignored afterwards.
/// </summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    /// <summary>The studio location (see the location ids on the class list) chosen as the shopper's home location.</summary>
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>One of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

public class BookClassRequest : StudioProfile
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : StudioProfile
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset, one of the times returned by the slots feature.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional trainer. Chosen from those free at that time when omitted.</summary>
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name (their email).</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(
    int Id,
    string? Name,
    string? Description,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? SpotsLeft,
    bool WaitlistAvailable);

public record StudioClassListResponse(string From, string To, IReadOnlyList<StudioClassDto> Classes, bool Truncated, int TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, string From, string To, IReadOnlyList<StudioSlotDto> Slots, bool Truncated);

public record StudioBookingResponse(
    string Kind,
    long BookingId,
    string Status,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? ClassId,
    int? SessionTypeId,
    int? LocationId,
    long? StaffId);

public record StudioTrainerDto(
    long? Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    string? Email,
    string? MobilePhone,
    string? HomePhone,
    string? WorkPhone,
    string? Address,
   
    string? City,
    string? State,
    string? PostalCode,
    string? Country,
    string? Bio,
    string? ImageUrl,
    bool? Active,
    bool? ClassTeacher,
    bool? AppointmentInstructor);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, int Limit, int Offset, int Returned, int TotalResults, bool HasMore);
