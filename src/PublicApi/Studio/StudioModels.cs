using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A class a shopper can attend. Times are ISO-8601 with their UTC offset.</summary>
public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Instructor { get; set; }
}

public class StudioClassListResponse
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public IReadOnlyList<StudioClassDto> Classes { get; set; } = Array.Empty<StudioClassDto>();

    /// <summary>True when the studio has more classes than could be read; narrow the range.</summary>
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
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public IReadOnlyList<StudioSlotDto> Slots { get; set; } = Array.Empty<StudioSlotDto>();
    public bool Truncated { get; set; }
}

/// <summary>
/// The details the studio asks of every new client. They are needed with a shopper's first booking only.
/// First and last name default to the user name when the shopper does not give them.
/// </summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    // Alternative names for the same details.
    public string? AddressLine1 { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? HowHeard { get; set; }
    public int? LocationId { get; set; }
}

public class StudioClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }

    /// <summary>One of the start times listed by the slots endpoint, with its UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
}

public class StudioAdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? UserName { get; set; }
    public int ClassId { get; set; }
}

public class StudioBookingDto
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? UserName { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioCancellationDto
{
    public long BookingId { get; set; }
    public bool Cancelled { get; set; } = true;
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
}

public class StudioTrainerListResponse
{
    public IReadOnlyList<StudioTrainerDto> Trainers { get; set; } = Array.Empty<StudioTrainerDto>();
    public bool Truncated { get; set; }
}
