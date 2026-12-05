using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Details the studio asks of every new client; only needed with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    /// <summary>Optional: the eShop identity has no name, so the studio name defaults to the username.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingBody : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingBody : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingBody
{
    public string? Username { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record StudioClassListResponse(Guid CorrelationId, IReadOnlyList<StudioClassDto> Classes, bool Truncated, int Total);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(Guid CorrelationId, int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(Guid CorrelationId, long BookingId, string Kind, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? ClassId, int? SessionTypeId, int? LocationId, long? StaffId);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerListResponse(Guid CorrelationId, IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int Total);
