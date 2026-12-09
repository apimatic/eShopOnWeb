using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The details the studio asks of every new client, given with the shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? DateOfBirth { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest : ClassBookingRequest
{
    /// <summary>The shopper's eShop user name or email.</summary>
    public string? Shopper { get; set; }
}

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(long BookingId, string Kind, int? ClassId, int? SessionTypeId, int? LocationId, long? StaffId,
    DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public record StudioCancelDto(long BookingId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active,
    bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated);
