using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>An error the endpoint answers with a status and a reason.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string reason, bool outcomeUnknown = false) : base(reason)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }

    /// <summary>True when a write may or may not have been carried out by the studio.</summary>
    public bool OutcomeUnknown { get; }
}

public record StudioClassDto(
    int ClassId, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? Location, string? Trainer, int? SpotsLeft);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool Partial);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool Partial);

public record StudioTrainerDto(
    long Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode,
    string? Country, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Partial);

/// <summary>Details the studio asks of every new client; required on the first booking only.</summary>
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

public class ClassBookingRequestBody : StudioProfile
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequestBody : StudioProfile
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequestBody
{
    public string? UserName { get; set; }
    public int? ClassId { get; set; }
}

public record StudioBookingResponse(long BookingId, string Kind, bool AlreadyBooked, DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public record StudioCancelResponse(long BookingId, bool Cancelled);
