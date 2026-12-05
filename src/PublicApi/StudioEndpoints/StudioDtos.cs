using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassDto(int Id, string? Name, string? Description, int? LocationId, string? LocationName,
    string? Trainer, DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsLeft);

public record StudioClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(long BookingId, string Kind, DateTimeOffset StartTime, DateTimeOffset EndTime, string Status);

public record StudioCancelDto(long BookingId, string Kind, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active, string? Bio,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated);

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}
