using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? SpotsLeft { get; set; }
}

public class ListStudioClassesResponse : BaseResponse
{
    public ListStudioClassesResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when part of the range could not be read; the list is then incomplete.</summary>
    public bool IsTruncated { get; set; }
    public int? TotalResults { get; set; }
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class ListStudioSlotsResponse : BaseResponse
{
    public ListStudioSlotsResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool IsTruncated { get; set; }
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
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
}

public class ListStudioTrainersResponse : BaseResponse
{
    public ListStudioTrainersResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool IsTruncated { get; set; }
    public int? TotalResults { get; set; }
    /// <summary>True when the studio masked every contact field (the staff user lacks viewing permission).</summary>
    public bool ContactDetailsMasked { get; set; }
}

/// <summary>The details the studio asks of every new client; required with the first booking only.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

public class BookClassRequest : BaseRequest
{
    public int ClassId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class BookAppointmentRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public int LocationId { get; set; }
    public long? StaffId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class AdminBookClassRequest : BaseRequest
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
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public string StudioClientId { get; set; } = "";
}
