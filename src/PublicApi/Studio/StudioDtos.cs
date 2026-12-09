using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; only needed with the shopper's first booking.</summary>
public class NewClientProfile
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
}

public class BookClassRequest : NewClientProfile
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : NewClientProfile
{
    public int? SessionTypeId { get; set; }
    /// <summary>An ISO-8601 date-time with its UTC offset, one of the times the slots endpoint returned.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Defaults to the shopper's home location.</summary>
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? ShopperUserName { get; set; }
    public int? ClassId { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    public string? Instructor { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassListResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>False when the list was cut short; the caller should narrow the range.</summary>
    public bool Complete { get; set; } = true;
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
}

public class StudioSlotListResponse
{
    public int SessionTypeId { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Complete { get; set; } = true;
}

public class StudioBookingResponse
{
    public Guid BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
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
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
}

public class StudioTrainerListResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Complete { get; set; } = true;
}
