using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A class a shopper can attend. Times are ISO-8601 with the studio's UTC offset for that instant.</summary>
public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? SpotsLeft { get; set; }
    public bool IsWaitlistAvailable { get; set; }
}

public class StudioClassListDto
{
    public IReadOnlyList<StudioClassDto> Classes { get; set; } = Array.Empty<StudioClassDto>();
    /// <summary>True when the studio has more classes in the range than were returned.</summary>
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
    public IReadOnlyList<StudioSlotDto> Slots { get; set; } = Array.Empty<StudioSlotDto>();
}

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class StudioNewClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class BookClassRequest : StudioNewClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : StudioNewClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public class StudioBookingDto
{
    public string BookingId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    /// <summary>True when the shopper was put on the class waitlist rather than given a place.</summary>
    public bool Waitlisted { get; set; }
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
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
    public string? EmpId { get; set; }
}

public class StudioTrainerListDto
{
    public IReadOnlyList<StudioTrainerDto> Trainers { get; set; } = Array.Empty<StudioTrainerDto>();
    public bool Truncated { get; set; }
}
