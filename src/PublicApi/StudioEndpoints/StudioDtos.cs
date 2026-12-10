using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioProfile
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfile
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int ClassId, string? Name, string? Description, string StartTime, string EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft);

public record StudioSlotDto(string StartTime, string EndTime);

public record ClassListResult(IReadOnlyList<StudioClassDto> Classes, bool IsComplete);

public record SlotListResult(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool IsComplete);

public record ClassBookingResult(long BookingId, int ClassId, string? Name, string StartTime, string EndTime);

public record AppointmentBookingResult(long BookingId, int SessionTypeId, int LocationId, string StartTime, string EndTime);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Bio,
    string? ImageUrl, string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address,
    string? City, string? State, string? PostalCode, string? Country, bool? Active, bool? ClassTeacher,
    bool? AppointmentInstructor, bool? IsMale, DateTimeOffset? EmploymentStart, DateTimeOffset? EmploymentEnd,
    string? EmpId);

public record TrainerListResult(IReadOnlyList<TrainerDto> Trainers, bool IsComplete);
