using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; required with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingBody : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingBody : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingBody
{
    /// <summary>The shopper's eShop username.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record ClassDto(int Id, string? Name, int? LocationId, string? LocationName, string? Instructor,
    DateTimeOffset StartTime, DateTimeOffset EndTime);

public record ClassListDto(IReadOnlyList<ClassDto> Classes, bool Truncated, int? NextOffset);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListDto(int SessionTypeId, IReadOnlyList<SlotDto> Slots);

public record BookingDto(long BookingId, string Kind, int? ClassId, int? SessionTypeId,
    DateTimeOffset StartTime, DateTimeOffset EndTime, bool WaitListed);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? ImageUrl,
    string? Bio, bool? Active, string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record TrainerListDto(IReadOnlyList<TrainerDto> Trainers, bool Truncated, int? NextOffset);
