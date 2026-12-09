using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class ClientProfile
{
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
    /// <summary>Optional; taken from the eShop identity when it is an email address.</summary>
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class BookClassRequest : ClientProfile
{
    public int ClassId { get; set; }
}

public class AdminBookClassRequest : ClientProfile
{
    public string ShopperUserName { get; set; } = string.Empty;
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : ClientProfile
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class ClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Instructor { get; set; }
    public int? SpotsLeft { get; set; }
}

public class ClassListResponse : BaseResponse
{
    public List<ClassDto> Classes { get; set; } = new();
    /// <summary>False when the studio has more classes than one request reads; narrow the range.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class SlotListResponse : BaseResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<SlotDto> Slots { get; set; } = new();
}

public class BookingResponse : BaseResponse
{
    public long BookingId { get; set; }
    public int? ClassId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class CancelResponse : BaseResponse
{
    public long BookingId { get; set; }
    public bool Cancelled { get; set; } = true;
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
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
}

public class TrainerListResponse : BaseResponse
{
    public List<TrainerDto> Trainers { get; set; } = new();
    public bool IsComplete { get; set; } = true;
    public int TotalAvailable { get; set; }
}
