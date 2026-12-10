using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; sent with the shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? TrainerName { get; set; }
    public int? SpotsLeft { get; set; }
    public bool WaitlistAvailable { get; set; }
}

public class StudioClassListResponse
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the studio has more classes than could be read; the list is then incomplete.</summary>
    public bool Truncated { get; set; }
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotListResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
}

public class StudioTrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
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
    public bool IsActive { get; set; }
    public bool TeachesClasses { get; set; }
    public bool TakesAppointments { get; set; }
}

public class StudioTrainerListResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}

public class ClassBookingRequest
{
    public int ClassId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class AppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class StudioBookingResponse
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}
