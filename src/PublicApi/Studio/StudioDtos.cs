using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    /// <summary>ISO-8601 date-time with the studio's UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public long? TrainerId { get; set; }
    public string? TrainerName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassListResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the list was cut short (too many pages for one answer); narrow the range.</summary>
    public bool Truncated { get; set; }
}

public class StudioSlotDto
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotListResponse
{
    public List<StudioSlotDto> Slots { get; set; } = new();
}

/// <summary>What the studio asks of every new client; given with the first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio: one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
    /// <summary>The studio location that becomes the client's home location.</summary>
    public int? HomeLocationId { get; set; }
}

public class StudioClassBookingRequest
{
    public int ClassId { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class StudioAppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>A start time taken from the session times list (any offset).</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? TrainerId { get; set; }
    public int? LocationId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class StudioAdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    /// <summary>Only needed when the shopper has no studio client yet.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class StudioBookingResponse
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int ClassId { get; set; }
    public int SessionTypeId { get; set; }
    public long? TrainerId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioCancelResponse
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? Name { get; set; }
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
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
}

public class StudioTrainerListResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public int TotalResults { get; set; }
    public bool Truncated { get; set; }
}
