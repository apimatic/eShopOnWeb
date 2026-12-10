using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client, given with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    /// <summary>Optional. The eShop identity carries no name; derived from it when not given.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with offset (as returned by the slots list).</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record ClassDto(int Id, string? Name, string? Program, int? LocationId, string? LocationName, string? Trainer,
    string StartTime, string EndTime, int? SpotsLeft);

public record ClassListResponse(string From, string To, IReadOnlyList<ClassDto> Classes, bool Truncated);

public record SlotDto(string StartTime, string EndTime);

public record SlotListResponse(int SessionTypeId, string From, string To, IReadOnlyList<SlotDto> Slots, bool Truncated);

public record BookingResponse(string BookingId, string Kind, int? ClassId, int? SessionTypeId, string? StartTime,
    string? EndTime, string Status);

public record CancelResponse(string BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active, bool? ClassTeacher,
    bool? AppointmentInstructor);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, bool Truncated);
