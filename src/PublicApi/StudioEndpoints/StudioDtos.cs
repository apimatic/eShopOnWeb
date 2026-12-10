using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? TrainerName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class ClassListResponse
{
    public List<ClassDto> Classes { get; set; } = new();
    /// <summary>true when the list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class SlotListResponse
{
    public int SessionTypeId { get; set; }
    public List<SlotDto> Slots { get; set; } = new();
}

/// <summary>Details the studio asks of every new client; only needed with the first booking.</summary>
public class NewClientDetails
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
    public string? Referral { get; set; }
}

public class BookClassRequestBody : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequestBody : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassRequestBody
{
    /// <summary>The shopper's eShop user name (or email).</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public class BookingResult
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class CancelResult
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
}

public class TrainerDto
{
    public long? Id { get; set; }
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
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
}

public class TrainerListResponse
{
    public List<TrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}
