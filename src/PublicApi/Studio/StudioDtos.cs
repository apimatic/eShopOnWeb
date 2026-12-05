using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; only needed with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset, one of the times returned by the slots list.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest : NewClientDetails
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    string? Trainer, int? MaxCapacity, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool IsComplete, int TotalResults);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool IsComplete);

public record StudioBookingDto(System.Guid BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId,
    long? StaffId, int? LocationId, string StartTime, string EndTime);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address,
    string? City, string? State, string? PostalCode, string? Country, bool? AppointmentInstructor, bool? ClassTeacher,
    bool? Active);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int TotalResults);
