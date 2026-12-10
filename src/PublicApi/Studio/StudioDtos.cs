using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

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
}

public class StudioClassListResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>False when the read was cut short by the page ceiling.</summary>
    public bool IsComplete { get; set; } = true;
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
    public List<StudioSlotDto> Slots { get; set; } = new();
}

/// <summary>Details the studio asks of every new client. Only needed on a shopper's first booking.</summary>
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
}

public class StudioClassBookingBody : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingBody : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class StudioAdminClassBookingBody
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioBookingDto
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public bool? Active { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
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
    public bool IsComplete { get; set; } = true;
}
