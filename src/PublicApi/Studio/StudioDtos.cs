using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(
    int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName,
    int? MaxCapacity, int? TotalBooked, bool IsWaitlistAvailable);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool IsPartial, int? TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

/// <summary>Details the studio asks of every new client; required only on the shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioBookingDto(
    Guid BookingId, string Kind, string Status, int? ClassId, long? AppointmentId,
    DateTimeOffset? StartTime, bool AlreadyBooked);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio, string? ImageUrl,
    bool IsClassTeacher, bool IsAppointmentInstructor,
    string? Email, string? MobilePhone, string? HomePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsPartial, int? TotalResults);
