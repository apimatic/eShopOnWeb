using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record ClassDto(int Id, string? Name, string? Description, string StartTime, string EndTime,
    int? LocationId, string? LocationName, long? InstructorId, string? InstructorName, int? SpotsRemaining);

public record ClassListResponse(string From, string To, IReadOnlyList<ClassDto> Classes, bool Truncated, int TotalResults, string? NextFrom);

public record SlotDto(string StartTime, string EndTime);

public record SlotListResponse(int SessionTypeId, string From, string To, IReadOnlyList<SlotDto> Slots, bool Truncated, string? NextFrom);

/// <summary>The details the studio asks of every new client; given with the first booking.</summary>
public class FirstBookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest
{
    public int ClassId { get; set; }
    public FirstBookingDetails? FirstBooking { get; set; }
}

public class AppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset, as returned by the slots endpoint.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
    public FirstBookingDetails? FirstBooking { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    public FirstBookingDetails? FirstBooking { get; set; }
}

public record ClassBookingResponse(long BookingId, int ClassId, string StartTime, string EndTime);

public record AppointmentBookingResponse(long BookingId, int SessionTypeId, int LocationId, long? StaffId, string StartTime, string EndTime);

public record CancelResponse(long BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active,
    bool? ClassTeacher, bool? AppointmentInstructor);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, bool Truncated, int? TotalResults);

public record ClientRef(string ClientId);

/// <summary>An eShop identity as the JWT names it. <see cref="Id"/> is the normalised user name and keys the claims.</summary>
public record StudioUser(string Id, string Name, string Email)
{
    public static StudioUser From(string userName)
    {
        var name = userName.Trim();
        return new StudioUser(name.ToLowerInvariant(), name, name);
    }
}
