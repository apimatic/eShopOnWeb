using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The details the studio asks of every new client, given with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time; with an offset it is converted to the studio's time, without one it is studio time.</summary>
    public string? StartTime { get; set; }
    /// <summary>Optional: a particular trainer.</summary>
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop identity (user name).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    /// <summary>Optional yyyy-MM-dd of the class; without it the next 180 days are searched.</summary>
    public string? ClassDate { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? Capacity { get; set; }
    public int? Booked { get; set; }
}

public class StudioClassListResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public int TotalResults { get; set; }
    /// <summary>False when a page cap stopped the list: the caller got part of it.</summary>
    public bool IsComplete { get; set; } = true;
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
}

public class StudioSlotListResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}

public class StudioBookingResponse
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public string Status { get; set; } = "Booked";
    /// <summary>True when this answer repeats the result of an earlier identical request.</summary>
    public bool Replayed { get; set; }
}

public class StudioCancelResponse
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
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
}

public class StudioTrainerListResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public int TotalResults { get; set; }
    public bool IsComplete { get; set; } = true;
}
