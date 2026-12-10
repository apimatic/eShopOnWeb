using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; only needed with a shopper's first booking.</summary>
public class StudioRegistration
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio: one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

public class BookClassBody : StudioRegistration
{
    public int? ClassId { get; set; }
}

public class BookAppointmentBody : StudioRegistration
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminBookClassBody : StudioRegistration
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, string? Staff, string? Location, int? SpotsLeft);

public record StudioClassList(IReadOnlyList<StudioClassDto> Classes, bool IsComplete);

public record StudioSlotDto(int SessionTypeId, string StartTime, string EndTime);

public record StudioSlotList(IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(Guid BookingId, string Kind, string Status, string? StartTime, string? EndTime, bool AlreadyBooked);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone, string? MobilePhone,
    string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? IsActive, bool? IsAppointmentInstructor, bool? IsClassTeacher);

public record StudioTrainerList(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete);
