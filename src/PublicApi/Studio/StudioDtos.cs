using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Everything the studio asks of a new client, given with the first booking.</summary>
public class FirstBookingDetails
{
    /// <summary>The studio location the shopper calls home.</summary>
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio: one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
    /// <summary>Optional; derived from the eShop identity when absent.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequestBody
{
    public int ClassId { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public FirstBookingDetails? Client { get; set; }
}

public class AppointmentBookingRequestBody
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
    public FirstBookingDetails? Client { get; set; }
}

public class AdminClassBookingRequestBody
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record StudioClassListResponse(List<StudioClassDto> Classes, bool IsPartial, int? TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, List<StudioSlotDto> Slots);

public record StudioBookingResponse(Guid BookingId, string Type, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? ClassId, int? SessionTypeId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? Country, string? PostalCode, string? Bio, bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListResponse(List<StudioTrainerDto> Trainers, bool IsPartial, int? TotalResults);
