using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; required on a shopper's first booking.</summary>
public class FirstBookingDetails
{
    /// <summary>The studio location the shopper picks as their home location.</summary>
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? HeardAbout { get; set; }
}

public class ClassBookingRequestBody : FirstBookingDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequestBody : FirstBookingDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset: one of the times returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Defaults to the shopper's home location.</summary>
    public int? LocationId { get; set; }
    /// <summary>Optional; must be a trainer who is free at that time. Otherwise a free trainer is chosen.</summary>
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequestBody : FirstBookingDetails
{
    /// <summary>The shopper's eShop user name (e-mail).</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime, int? LocationId, string? LocationName,
    string? Trainer, int? MaxCapacity, int? TotalBooked, bool IsFull);

public record StudioClassListDto(DateOnly From, DateOnly To, bool IsPartial, IReadOnlyList<StudioClassDto> Classes);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Slots);

public record ClassBookingDto(long BookingId, int ClassId, DateTimeOffset? StartTime, DateTimeOffset? EndTime, string Status);

public record AppointmentBookingDto(long BookingId, int SessionTypeId, int LocationId, long? StaffId,
    DateTimeOffset StartTime, DateTimeOffset? EndTime, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active,
    bool? ClassTeacher, bool? AppointmentInstructor);

public record TrainerListDto(bool IsPartial, IReadOnlyList<TrainerDto> Trainers);
