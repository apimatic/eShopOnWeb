using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client, given with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobileNumber { get; set; }
    public string? HowHeardOfStudio { get; set; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest : NewClientDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int ClassId, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(long BookingId, int? ClassId, int? SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, long? StaffId, string Status);

public record StudioCancellationDto(long BookingId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? ClassTeacher, bool? AppointmentInstructor, bool? Active);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated);
