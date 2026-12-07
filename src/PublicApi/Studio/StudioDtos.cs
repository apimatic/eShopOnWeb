using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class ClientDetailsRequest
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralType { get; set; }
    public int? HomeLocationId { get; set; }
}

public class ClassBookingRequest : ClientDetailsRequest
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : ClientDetailsRequest
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public string? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? StaffName { get; set; }
    public int? AvailableSpots { get; set; }
}

public class StudioClassesResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    public bool Truncated { get; set; }
    public int? TotalResults { get; set; }
}

public class StudioSlotDto
{
    public DateOnly Date { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotsResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
}

public class StudioBookingResponse
{
    public string BookingId { get; set; } = string.Empty;
    public string ProviderBookingId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string Status { get; set; } = string.Empty;
}

public class StudioTrainerDto
{
    public long Id { get; set; }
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
    public bool Active { get; set; }
    public bool ClassTeacher { get; set; }
    public bool AppointmentInstructor { get; set; }
}

public class StudioTrainersResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
    public int? TotalResults { get; set; }
}
