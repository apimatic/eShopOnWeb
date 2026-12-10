using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details every new studio client must give; only needed with the first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>Calendar date, yyyy-MM-dd.</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

public class BookClassBody : NewClientDetails
{
    public int ClassId { get; set; }
}

public class BookAppointmentBody : NewClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset, as returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminBookClassBody
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool IsComplete, int? TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(Guid BookingId, string Kind, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? ClassId, int? SessionTypeId);

public record StudioCancelDto(Guid BookingId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? Active, bool? AppointmentInstructor, bool? ClassTeacher, string? Bio);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int? TotalResults);
