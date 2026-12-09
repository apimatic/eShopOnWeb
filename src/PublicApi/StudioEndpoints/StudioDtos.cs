using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Details the studio asks of every new client, given with a shopper's first booking.</summary>
public class StudioProfileRequest
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : StudioProfileRequest
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfileRequest
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with offset, as returned by the slots endpoint.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    /// <summary>yyyy-MM-dd, the site-local day of the class when known (default: the next 31 days).</summary>
    public string? ClassDate { get; set; }
}

public record StudioClassDto(int Id, string? Name, string? Description, string StartTime, string EndTime,
    int? LocationId, string? LocationName, string? TrainerName);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(long BookingId, string Kind, string StartTime, string EndTime);

public record StudioCancelResponse(long BookingId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active, bool? AppointmentInstructor,
    bool? ClassTeacher);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated);

public record StudioError(int StatusCode, string Message);
