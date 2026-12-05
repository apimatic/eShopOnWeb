using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The details the studio asks of every new client; sent with a shopper's first booking.</summary>
public class NewClientDetails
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
    /// <summary>How the shopper heard of the studio (one of the studio's referral choices).</summary>
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest
{
    public int ClassId { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public NewClientDetails? Client { get; set; }
}

public class AppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public NewClientDetails? Client { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record ClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    string? Trainer, int? LocationId, string? LocationName, int? SpotsLeft);

public record ClassListResponse(IReadOnlyList<ClassDto> Classes, int TotalCount, bool Truncated);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, IReadOnlyList<SlotDto> Slots, int TotalCount, int PageIndex, int PageCount, bool Truncated);

public record BookingResponse(long BookingId, string Kind, int? ClassId, int? SessionTypeId, long? StaffId,
    DateTimeOffset StartTime, DateTimeOffset EndTime, bool AlreadyBooked);

public record CancelResponse(long BookingId, bool Cancelled);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active, bool? AppointmentInstructor, bool? ClassTeacher);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, int TotalCount, int PageCount, int PageIndex);
