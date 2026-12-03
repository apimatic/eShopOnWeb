using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client, given with a shopper's first booking.</summary>
public class ClientDetailsRequest
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest
{
    public int ClassId { get; set; }
    public ClientDetailsRequest? Client { get; set; }
}

public class AppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 with offset; read as the instant it names.</summary>
    public DateTimeOffset StartTime { get; set; }
    public ClientDetailsRequest? Client { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record InstructorDto(long? Id, string? Name);

public record ClassDto(int Id, string? Name, string? Description, int? LocationId, string? LocationName,
    DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsLeft, InstructorDto? Instructor);

public record ClassListDto(IReadOnlyList<ClassDto> Classes, bool IsComplete, int? TotalResults);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListDto(int SessionTypeId, IReadOnlyList<SlotDto> Slots);

public record BookingDto(long BookingId, string Kind, int? ClassId, DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public record LinkedClient(string ClientId);

public record CancelledBooking(long BookingId);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio, string? ImageUrl,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record TrainerListDto(IReadOnlyList<TrainerDto> Trainers, bool IsComplete, int? TotalResults);
