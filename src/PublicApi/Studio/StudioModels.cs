using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; only read on a shopper's first booking.</summary>
public class NewClientDetails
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
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time. Without an offset it is read as studio local time.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest
{
    public string? ShopperUserName { get; set; }
    public int? ClassId { get; set; }
}

public record ClassDto(int Id, string? Name, string? Description, string StartTime, string EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? Capacity, int? SpotsLeft);

public record ClassListDto(string From, string To, IReadOnlyList<ClassDto> Classes, bool IsPartial, int TotalResults);

public record SlotDto(string StartTime, string EndTime);

public record SlotListDto(int SessionTypeId, string From, string To, IReadOnlyList<SlotDto> Slots);

public record BookingDto(string BookingId, string Kind, string Status, string StartTime, string EndTime,
    int? ClassId, int? SessionTypeId);

public record CancelDto(string BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, bool? Active, bool? TeachesClasses,
    bool? TakesAppointments, string? Bio, string? ImageUrl);

public record TrainerListDto(IReadOnlyList<TrainerDto> Trainers, bool IsPartial, int TotalResults);
