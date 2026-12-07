using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public long? StaffId { get; set; }
    public string? StaffName { get; set; }
    public int? TotalBooked { get; set; }
    public int? MaxCapacity { get; set; }
    public bool? IsWaitlistAvailable { get; set; }
    public bool? IsEnrolled { get; set; }
    public bool? IsAvailable { get; set; }
}

public sealed class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public sealed class StudioTrainerDto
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
    public bool? Active { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
}

public sealed class StudioClassBookingResult
{
    public long VisitId { get; set; }
    public int ClassId { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? WaitlistEntryId { get; set; }
}

public sealed class StudioAppointmentResult
{
    public long AppointmentId { get; set; }
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public sealed class StudioClientInfo
{
    public string ClientId { get; set; } = string.Empty;
    public long? UniqueId { get; set; }
    public int HomeLocationId { get; set; }
}
