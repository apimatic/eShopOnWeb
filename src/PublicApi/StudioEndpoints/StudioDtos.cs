using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public class StudioClientDetails : BaseRequest
{
    /// <summary>Home location the shopper chooses on the first booking. Defaults to the booked class/session location.</summary>
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }

    // Accepted aliases for the same details.
    public string? StreetAddress { get => AddressLine1; set => AddressLine1 ??= value; }
    public string? ZipCode { get => PostalCode; set => PostalCode ??= value; }
    public string? DateOfBirth { get => BirthDate; set => BirthDate ??= value; }
    public string? MobileNumber { get => MobilePhone; set => MobilePhone ??= value; }
    public string? HowHeard { get => ReferredBy; set => ReferredBy ??= value; }
}

public class StudioClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a specific trainer; otherwise any free trainer is used.</summary>
    public long? StaffId { get; set; }
}

public class StudioAdminClassBookingRequest : StudioClientDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? TrainerName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassesResponse : BaseResponse
{
    public StudioClassesResponse(Guid correlationId) : base(correlationId) { }
    public StudioClassesResponse() { }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when a page cap cut the list short.</summary>
    public bool Truncated { get; set; }
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
}

public class StudioSlotsResponse : BaseResponse
{
    public StudioSlotsResponse(Guid correlationId) : base(correlationId) { }
    public StudioSlotsResponse() { }
    public int SessionTypeId { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class StudioBookingDto
{
    public string BookingId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? TrainerId { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }
    public StudioBookingResponse() { }
    public StudioBookingDto Booking { get; set; } = new();
}

public class StudioCancelResponse : BaseResponse
{
    public StudioCancelResponse(Guid correlationId) : base(correlationId) { }
    public StudioCancelResponse() { }
    public string BookingId { get; set; } = string.Empty;
    public string Status { get; set; } = "Cancelled";
}

public class StudioTrainerDto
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
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
}

public class StudioTrainersResponse : BaseResponse
{
    public StudioTrainersResponse(Guid correlationId) : base(correlationId) { }
    public StudioTrainersResponse() { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}
