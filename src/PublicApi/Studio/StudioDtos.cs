using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; required with a shopper's first booking only.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral sources).</summary>
    public string? Referral { get; set; }
}

public class ClassBookingRequest
{
    public int ClassId { get; set; }
    /// <summary>Required only with the shopper's first booking.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class AppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    /// <summary>Required only with the shopper's first booking.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Instructor, int? SpacesLeft);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool IsComplete);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool IsComplete);

public record StudioBookingResponse(long BookingId, string Kind, string Status, DateTimeOffset? StartTime, DateTimeOffset? EndTime,
    int? ClassId, long? StaffId);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active,
    bool? AppointmentInstructor, bool? ClassTeacher, string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country, string? Bio, string? ImageUrl);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete);

public record StudioErrorResponse(string Reason);
