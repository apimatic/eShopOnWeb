using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; only needed with the first booking.</summary>
public class ClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>Date of birth, yyyy-MM-dd.</summary>
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class BookClassRequest : ClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : ClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Start of the session, ISO-8601 with UTC offset (as returned by the slots endpoint).</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional trainer; when omitted the first available trainer is used.</summary>
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest : ClientDetails
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? UserName { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    string? TrainerName, int? Capacity, int? Booked);

public record StudioClassListResponse(
    string From, string To, List<StudioClassDto> Classes, bool IsPartial, int TotalResults);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotsResponse(int SessionTypeId, string From, string To, List<StudioSlotDto> Slots);

public record StudioBookingDto(
    Guid BookingId, string Kind, int? ClassId, int? SessionTypeId, long? TrainerId, int? LocationId,
    string StartTime, string EndTime);

public record StudioCancelResponse(Guid BookingId, string Status);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, bool Active,
    bool ClassTeacher, bool AppointmentInstructor, string? Email, string? HomePhone, string? MobilePhone,
    string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    string? Bio, string? ImageUrl);

public record StudioTrainersResponse(List<StudioTrainerDto> Trainers, bool IsPartial, int TotalResults);
