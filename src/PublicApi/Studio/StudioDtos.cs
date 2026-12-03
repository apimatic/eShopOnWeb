using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client, given with a shopper's first booking.</summary>
public class StudioProfileRequest
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    // Other names for the same details.
    [JsonPropertyName("addressLine1")] public string? AddressLine1 { set => StreetAddress ??= value; }
    [JsonPropertyName("birthDate")] public string? BirthDate { set => DateOfBirth ??= value; }
    [JsonPropertyName("mobileNumber")] public string? MobileNumber { set => MobilePhone ??= value; }
    [JsonPropertyName("referralSource")] public string? ReferralSource { set => ReferredBy ??= value; }
}

public class BookClassRequest : StudioProfileRequest
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : StudioProfileRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 with a UTC offset, as the slot list returned it.</summary>
    public string? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

/// <summary>The shopper's studio details are only needed when they are not a studio client yet.</summary>
public class AdminBookClassRequest : StudioProfileRequest
{
    /// <summary>The shopper's eShop user name (or email).</summary>
    public string? Shopper { get; set; }
    [JsonPropertyName("shopperUserName")] public string? ShopperUserName { set => Shopper ??= value; }
    public int ClassId { get; set; }
}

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
    public int? SpotsLeft { get; set; }
}

public class StudioClassListResponse : BaseResponse
{
    public StudioClassListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    public bool Truncated { get; set; }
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
    public long BookingId { get; set; }
    /// <summary>"class" or "appointment"</summary>
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string Status { get; set; } = "booked";
    /// <summary>True when this is the answer to an earlier identical request.</summary>
    public bool Replayed { get; set; }
}

public class StudioCancelResponse : BaseResponse
{
    public StudioCancelResponse(Guid correlationId) : base(correlationId) { }
    public long BookingId { get; set; }
    public string Status { get; set; } = "cancelled";
}

public class StudioTrainerDto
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

public class StudioTrainerListResponse : BaseResponse
{
    public StudioTrainerListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
    public int? TotalResults { get; set; }
}
