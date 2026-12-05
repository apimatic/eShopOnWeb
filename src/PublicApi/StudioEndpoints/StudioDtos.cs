using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Details the studio asks of every new client; only needed with the first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    public bool AnyProvided =>
        HomeLocationId is not null || !string.IsNullOrWhiteSpace(AddressLine1) || !string.IsNullOrWhiteSpace(City) ||
        !string.IsNullOrWhiteSpace(State) || !string.IsNullOrWhiteSpace(PostalCode) || !string.IsNullOrWhiteSpace(BirthDate) ||
        !string.IsNullOrWhiteSpace(MobilePhone) || !string.IsNullOrWhiteSpace(ReferredBy);
}

public class BookClassBody : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentBody : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset, one of the times returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassBody : StudioClientDetails
{
    /// <summary>The shopper's eShop user name (e-mail).</summary>
    public string? Shopper { get; set; }
    public string? ShopperEmail { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(
    int ClassId, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, long? TrainerId, string? TrainerName, int? SpotsLeft);

public record StudioClassesDto(IReadOnlyList<StudioClassDto> Classes);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotsDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(
    string Kind, long BookingId, int? ClassId, int? SessionTypeId, string Status, DateTimeOffset? StartTime, DateTimeOffset? EndTime,
    string StudioClientId);

public record StudioCancelDto(long BookingId, string Status);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone, string? MobilePhone,
    string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country, bool? Active,
    bool? ClassTeacher, bool? AppointmentInstructor, string? Bio, string? ImageUrl);

public record StudioTrainersDto(IReadOnlyList<StudioTrainerDto> Trainers);
