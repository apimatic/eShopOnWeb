using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class ClassDto
{
    public int ClassId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? SpotsLeft { get; set; }
}

public class ClassListResponse
{
    public List<ClassDto> Items { get; set; } = new();
    public int TotalResults { get; set; }
    public bool IsTruncated { get; set; }
}

public class SlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class SlotListResponse
{
    public int SessionTypeId { get; set; }
    public List<SlotDto> Items { get; set; } = new();
    public bool IsTruncated { get; set; }
}

public class TrainerDto
{
    public long Id { get; set; }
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
    public string? ImageUrl { get; set; }
    public string? Bio { get; set; }
    public bool Active { get; set; }
    public bool ClassTeacher { get; set; }
    public bool AppointmentInstructor { get; set; }
}

public class TrainerListResponse
{
    public List<TrainerDto> Items { get; set; } = new();
    public int TotalResults { get; set; }
    public bool IsTruncated { get; set; }
}

public class BookingResponse
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public string? Name { get; set; }
    public long? TrainerId { get; set; }
    public string? Trainer { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string Status { get; set; } = string.Empty;
}

public class CancelResponse
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "cancelled";
}

/// <summary>What the studio asks of every new client; given with a shopper's first booking.</summary>
public class ClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : ClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : ClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest : ClientDetails
{
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}
