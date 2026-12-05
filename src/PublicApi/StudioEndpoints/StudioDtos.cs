using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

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
    public string? TrainerName { get; set; }
    public int? MaxCapacity { get; set; }
    public int? TotalBooked { get; set; }
    public bool? IsWaitlistAvailable { get; set; }
}

public class StudioClassListResponse : BaseResponse
{
    public StudioClassListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>False when a page cap stopped the walk, so the list may be missing classes.</summary>
    public bool IsComplete { get; set; } = true;
    public int? TotalResults { get; set; }
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotListResponse : BaseResponse
{
    public StudioSlotListResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class StudioBookingDto : BaseResponse
{
    public StudioBookingDto(Guid correlationId) : base(correlationId) { }
    public Guid BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Bio { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public string? Email { get; set; }
    public string? MobilePhone { get; set; }
    public string? HomePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
}

public class StudioTrainerListResponse : BaseResponse
{
    public StudioTrainerListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool IsComplete { get; set; } = true;
    public int? TotalResults { get; set; }
}

/// <summary>What the studio asks of every new client; given with the first booking.</summary>
public abstract class StudioNewClientRequest : BaseRequest
{
    /// <summary>The caller, taken from the JWT; never from the body.</summary>
    [JsonIgnore]
    public string Username { get; set; } = string.Empty;

    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? ReferredBy { get; set; }
}
