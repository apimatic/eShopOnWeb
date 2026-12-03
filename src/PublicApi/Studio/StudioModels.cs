using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; required with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>Date of birth, yyyy-MM-dd.</summary>
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class AdminClassBookingRequest : ClassBookingRequest
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? UserName { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset; must be one of the times listed by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional trainer; when omitted any free trainer is used.</summary>
    public long? StaffId { get; set; }
}

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? Location,
    string? Instructor, int? SpotsLeft);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool IsPartial, int? NextOffset);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(long BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId,
    string? StartTime, string? EndTime);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? Country, string? PostalCode, string? Bio, string? ImageUrl, bool? Active);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsPartial, int? NextOffset);
