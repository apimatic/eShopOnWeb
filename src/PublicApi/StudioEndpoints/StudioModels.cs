using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client, given with the shopper's first booking.</summary>
public class StudioRegistration
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest
{
    public int? ClassId { get; set; }
    public StudioRegistration? Registration { get; set; }
}

public class AppointmentBookingRequest
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public System.DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public StudioRegistration? Registration { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
    public StudioRegistration? Registration { get; set; }
}

public record StudioClassDto(int ClassId, string? Name, string? Staff, string? Location, string StartTime, string EndTime, int? SpacesLeft);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool Complete, int TotalResults);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool Complete, int TotalDays);

public record StudioBookingDto(string BookingId, string Kind, int? ClassId, string StartTime, string EndTime, bool Created);

public record StudioCancelDto(string BookingId, string Status);

public record StudioTrainerDto(
    long? Id, string? Name, string? DisplayName, string? FirstName, string? LastName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? Active);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Complete, int TotalResults);
