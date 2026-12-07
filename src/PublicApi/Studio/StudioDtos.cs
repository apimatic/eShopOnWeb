using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioLocationDto
{
    public int? Id { get; set; }
    public string? Name { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public StudioLocationDto? Location { get; set; }
    public string? Trainer { get; set; }
    public int? SpotsRemaining { get; set; }
}

public class ListClassesResponse
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the studio has more classes in the range than were returned.</summary>
    public bool Truncated { get; set; }
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
}

public class ListSlotsResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
}

/// <summary>The details the studio asks of every new client; needed only with the first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
}

public class BookClassRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>Defaults to the client's home location.</summary>
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public string? StartTime { get; set; }
    /// <summary>Optional trainer; when omitted any free trainer is used.</summary>
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest : StudioClientDetails
{
    /// <summary>The shopper's eShop user name (or e-mail).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class BookingResponse
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public string Status { get; set; } = "Booked";
}

public class CancelBookingResponse
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
}

public class TrainerDto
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
    public bool? IsMale { get; set; }
    public bool? Active { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
}

public class ListTrainersResponse
{
    public List<TrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}
