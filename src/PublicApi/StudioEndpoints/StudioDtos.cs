using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record ClassDto(
    int Id,
    string Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? SpotsLeft);

public record ClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<ClassDto> Classes, bool IsComplete);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<SlotDto> Slots);

/// <summary>The details the studio asks of every new client; only read at a shopper's first booking.</summary>
public class ClientDetailsRequest
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : ClientDetailsRequest
{
    public int? ClassId { get; set; }

    /// <summary>The class's startTime as listed by GET /api/studio/classes; optional, narrows the lookup.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AppointmentBookingRequest : ClientDetailsRequest
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }

    /// <summary>One of the start times listed by GET /api/studio/slots.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public record BookingResponse(
    string Kind,
    long BookingId,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? ClassId,
    int? SessionTypeId,
    int? LocationId);

public record TrainerDto(
    long? Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    string? Email,
    string? HomePhone,
    string? MobilePhone,
    string? WorkPhone,
    string? Address,
    string? City,
    string? State,
    string? PostalCode,
    string? Country,
    string? Bio,
    string? ImageUrl,
    bool? Active,
    bool? ClassTeacher,
    bool? AppointmentInstructor);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, bool IsComplete);
