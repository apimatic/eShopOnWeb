using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What a first-time shopper tells the studio.</summary>
public class FirstBookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralType { get; set; }
}

public class ClassBookingRequest : FirstBookingDetails
{
    public int? ClassId { get; set; }
    /// <summary>The day of the class (speeds up finding it); optional.</summary>
    public DateOnly? ClassDate { get; set; }
    public bool? JoinWaitlist { get; set; }
}

public class AppointmentBookingRequest : FirstBookingDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset, as returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The eShop user name of the shopper...</summary>
    public string? ShopperUserName { get; set; }
    /// <summary>...or the shopper's studio client id.</summary>
    public string? ClientId { get; set; }
    public int? ClassId { get; set; }
    public DateOnly? ClassDate { get; set; }
    public bool? JoinWaitlist { get; set; }
}

public record ClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime, int? LocationId,
    string? LocationName, string? Trainer, bool IsFull, bool WaitlistAvailable, int? SpotsLeft);

public record ClassListDto(IReadOnlyList<ClassDto> Classes, DateOnly From, DateOnly To, int TotalResults, bool IsComplete);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<SlotDto> Slots, bool IsComplete);

public record BookingDto(Guid BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId,
    DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public record CancelDto(Guid BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode,
    string? Country, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor);

public record TrainerListDto(IReadOnlyList<TrainerDto> Trainers, int TotalResults, bool IsComplete);
