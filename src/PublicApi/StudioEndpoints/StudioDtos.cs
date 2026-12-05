using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What a shopper may know about a trainer: name and picture only, never contact details.</summary>
public record ShopperTrainerDto(long? Id, string? Name, string? ImageUrl);

public record StudioLocationDto(int? Id, string? Name);

public record StudioClassDto(
    int ClassId, string? Name, string? Description, string StartTime, string EndTime,
    StudioLocationDto? Location, ShopperTrainerDto? Trainer, int? SpotsLeft);

public record StudioClassListResponse(string From, string To, bool IsComplete, int TotalResults, List<StudioClassDto> Classes);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListResponse(int SessionTypeId, string? SessionTypeName, bool IsComplete, List<StudioSlotDto> Slots);

public record AdminTrainerDto(
    long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? ImageUrl, string? Bio,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? AppointmentInstructor, bool? ClassTeacher);

public record AdminTrainerListResponse(bool IsComplete, int TotalResults, List<AdminTrainerDto> Trainers);

public record StudioBookingResponse(long BookingId, string Kind, int TargetId, string StartTime, string EndTime, string Status, bool AlreadyExisted);

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class FirstBookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest
{
    public int ClassId { get; set; }
    public FirstBookingDetails? Details { get; set; }
}

public class AppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public FirstBookingDetails? Details { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    public FirstBookingDetails? Details { get; set; }
}
