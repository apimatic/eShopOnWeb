using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A class shoppers can attend. Times are ISO-8601 date-times with the studio's UTC offset.</summary>
public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? MaxCapacity { get; set; }
    public int? SpotsLeft { get; set; }
    public bool IsFull { get; set; }
    public bool IsWaitlistAvailable { get; set; }
}

public class StudioClassListResponse : BaseResponse
{
    public StudioClassListResponse(Guid correlationId) : base(correlationId) { }

    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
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
    public int LengthMinutes { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

/// <summary>New-client details asked of a shopper with their first booking.</summary>
public class StudioProfileRequest
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? Referral { get; set; }
}

public class StudioClassBookingRequest : StudioProfileRequest
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioProfileRequest
{
    public int SessionTypeId { get; set; }

    /// <summary>ISO-8601 date-time with UTC offset of the session start (one of the times from /api/studio/slots).</summary>
    public DateTimeOffset StartTime { get; set; }

    public int? LocationId { get; set; }
    public long? TrainerId { get; set; }
}

public class StudioAdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }

    public long BookingId { get; set; }
    public string Kind { get; set; } = "";
    public string? Name { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public long? TrainerId { get; set; }
}

public class StudioCancelResponse : BaseResponse
{
    public StudioCancelResponse(Guid correlationId) : base(correlationId) { }

    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public bool? Active { get; set; }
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
}

public class StudioTrainerListResponse : BaseResponse
{
    public StudioTrainerListResponse(Guid correlationId) : base(correlationId) { }

    public List<StudioTrainerDto> Trainers { get; set; } = new();
}
