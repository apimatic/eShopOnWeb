using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The details the studio asks of every new client; given with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    /// <summary>Alias of <see cref="AddressLine1"/>.</summary>
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public int? HomeLocationId { get; set; }
}

public class ClassBookingBody : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingBody : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    public DateTimeOffset StartDateTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingBody
{
    public string? ShopperUserName { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft, bool IsWaitlistAvailable);

public record StudioClassesResponse(string CorrelationId, DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes, bool IsComplete, int TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotsResponse(string CorrelationId, int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Slots, bool IsComplete);

public record StudioBookingResponse(
    string CorrelationId, string Kind, long BookingId, int? ClassId, int? SessionTypeId,
    DateTimeOffset? StartTime, DateTimeOffset? EndTime, string Status);

public record StudioCancelResponse(string CorrelationId, string Kind, long BookingId, string Status);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio,
    string? Email, string? MobilePhone, string? HomePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? IsAppointmentInstructor, bool? IsClassTeacher);

public record StudioTrainersResponse(string CorrelationId, IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int TotalResults);
