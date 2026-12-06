using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; required with a shopper's first booking.</summary>
public class NewClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingBody : NewClientDetails
{
    public int? ClassId { get; set; }
    /// <summary>The class's startTime exactly as the class list returned it.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AppointmentBookingBody : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingBody
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public record BookingResponse(
    string Kind,
    long BookingId,
    int? ClassId,
    int? SessionTypeId,
    long? StaffId,
    int? LocationId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record ClassItem(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? SpotsLeft);

public record ClassListResponse(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<ClassItem> Classes,
    bool IsComplete,
    int? NextOffset);

public record SlotItem(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, IReadOnlyList<SlotItem> Slots, bool IsComplete);

public record TrainerDto(
    long? Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    bool? Active,
    bool? AppointmentInstructor,
    bool? ClassTeacher,
    string? Email,
    string? HomePhone,
    string? MobilePhone,
    string? WorkPhone,
    string? Address,
    string? City,
    string? State,
    string? PostalCode,
    string? Country);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, bool IsComplete, int? NextOffset);
