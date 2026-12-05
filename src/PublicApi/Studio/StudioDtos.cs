using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A class shoppers can attend. Times are ISO-8601 date-times with the studio's UTC offset.</summary>
public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public long? TrainerId { get; set; }
    public string? TrainerName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassListDto
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>False when a bound stopped the walk before the studio's whole timetable was read.</summary>
    public bool IsComplete { get; set; }
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotListDto
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}

public class StudioBookingDto
{
    public long BookingId { get; set; }
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class StudioCancellationDto
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public bool Cancelled { get; set; } = true;
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? Name { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? MobilePhone { get; set; }
    public string? HomePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
}

public class StudioTrainerListDto
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public int? TotalResults { get; set; }
    public bool IsComplete { get; set; }
}

/// <summary>What the studio asks of every new client. Required on a shopper's first booking only.</summary>
public class StudioNewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}
