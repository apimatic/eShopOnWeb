using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record ClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime, int? LocationId,
    string? LocationName, string? Trainer, int? SpotsLeft);

public record ClassListResponse(List<ClassDto> Classes, bool Truncated, int? TotalResults);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, List<SlotDto> Slots, bool Truncated);

/// <summary>What the studio asks of every new client, given with the first booking.</summary>
public class ClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
}

public class BookClassRequest : ClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : ClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminBookClassRequest
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record BookingResponse(string BookingId, string Kind, string Status, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? Active);

public record TrainerListResponse(List<TrainerDto> Trainers, bool Truncated, int? TotalResults);

public record ErrorBody(string Message);
