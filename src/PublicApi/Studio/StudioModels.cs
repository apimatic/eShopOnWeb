using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A class shoppers can attend. Times are ISO-8601 date-times with the studio's UTC offset.</summary>
public class StudioClassDto
{
    public int ClassId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public string? StaffName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassListResponse : BaseResponse
{
    public StudioClassListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>False when the answer was cut short: ask again from the day after <see cref="CoveredThrough"/>.</summary>
    public bool IsComplete { get; set; } = true;
    public string? CoveredThrough { get; set; }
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
    public bool IsComplete { get; set; } = true;
    public string? CoveredThrough { get; set; }
}

/// <summary>Details the studio asks of every new client, given with the first booking.</summary>
public class NewClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

public class StudioBookingDto
{
    public string BookingId { get; set; } = "";
    public string Kind { get; set; } = "";
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }
    public StudioBookingDto? Booking { get; set; }
}

public class StudioCancelResponse : BaseResponse
{
    public StudioCancelResponse(Guid correlationId) : base(correlationId) { }
    public string BookingId { get; set; } = "";
    public string Status { get; set; } = "cancelled";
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
    public bool? IsMale { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
    public string? EmploymentStart { get; set; }
    public string? EmploymentEnd { get; set; }
}

public class StudioTrainerListResponse : BaseResponse
{
    public StudioTrainerListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool IsComplete { get; set; } = true;
    public int? TotalResults { get; set; }
}
