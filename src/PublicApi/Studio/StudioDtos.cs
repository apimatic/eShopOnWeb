using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioLocationDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
}

public class StudioClassDto
{
    public int ClassId { get; set; }
    public string? Name { get; set; }
    /// <summary>ISO-8601 date-time with the studio's UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public StudioLocationDto? Location { get; set; }
    public string? Trainer { get; set; }
    public int? Capacity { get; set; }
    public int? Booked { get; set; }
}

public class StudioClassListDto
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>How many classes Mindbody reported for the range.</summary>
    public int TotalResults { get; set; }
    /// <summary>True when the walk over Mindbody's pages stopped at the cap: the list is incomplete.</summary>
    public bool Truncated { get; set; }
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
    public int TotalResults { get; set; }
    public bool Truncated { get; set; }
}

public class StudioTrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool TeachesClasses { get; set; }
    public bool TakesAppointments { get; set; }
}

public class StudioTrainerListDto
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public int TotalResults { get; set; }
    public bool Truncated { get; set; }
}

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class BookClassRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with offset; one of the times the slots list offers.</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminBookClassRequest : StudioClientDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? ShopperUserName { get; set; }
    public int ClassId { get; set; }
}

public record StudioBookingDto
{
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public StudioLocationDto? Location { get; set; }
    public string Status { get; set; } = "booked";
}

public class StudioCancelDto
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "cancelled";
}
