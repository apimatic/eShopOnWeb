using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; only needed with a shopper first booking.</summary>
public class StudioClientDetails
{
    /// <summary>Defaults to the eShop identity (local part of the e-mail) when not given.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>Date of birth, yyyy-MM-dd.</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio referral types.</summary>
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset, as listed by /api/studio/slots.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a specific trainer; otherwise any trainer who is free.</summary>
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest : StudioClientDetails
{
    /// <summary>The shopper's eShop user name (their e-mail).</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? MaxCapacity { get; set; }
    public int? TotalBooked { get; set; }
}

public class StudioClassListResponse
{
    public IReadOnlyList<StudioClassDto> Classes { get; set; } = [];
    public bool Truncated { get; set; }
    public int TotalResults { get; set; }
}

public class StudioSlotDto
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotListResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public IReadOnlyList<StudioSlotDto> Slots { get; set; } = [];
}

public class StudioTrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public bool? Active { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
}

public class StudioTrainerListResponse
{
    public IReadOnlyList<StudioTrainerDto> Trainers { get; set; } = [];
    public bool Truncated { get; set; }
    public int TotalResults { get; set; }
}

public class StudioBookingResponse
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = "";
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public bool Paid { get; set; }
    public string Status { get; set; } = "Booked";
}

public class StudioCancelResponse
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
}
