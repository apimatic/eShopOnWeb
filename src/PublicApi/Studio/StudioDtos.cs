using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; needed with the first booking only.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class BookClassRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : NewClientDetails
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset, as returned by the slots/bookable times.</summary>
    public DateTimeOffset StartTime { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int ClassId, string? Name, int? LocationId, string? LocationName, string? Trainer,
    DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsRemaining);

public record ClassListResponse(List<StudioClassDto> Items, bool IsComplete, int TotalResults);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, List<SlotDto> Items, bool IsComplete);

public record BookingResponse(long BookingId, string Kind, DateTimeOffset? StartTime, DateTimeOffset? EndTime, int? ClassId);

public record CancelResponse(long BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, bool? IsClassTeacher, bool? IsAppointmentInstructor);

public record TrainerListResponse(List<TrainerDto> Items, bool IsComplete, int TotalResults);
