using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Details the studio asks of every new client; required with the first booking only.</summary>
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
    /// <summary>ISO-8601 date-time with offset, one of the times returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime, int? LocationId, string? Trainer, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool IsTruncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(string BookingId, string Status, DateTimeOffset? StartTime, DateTimeOffset? EndTime, int? ClassId, int? SessionTypeId);

public record StudioCancelDto(string BookingId, string Status);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool IsTruncated);
