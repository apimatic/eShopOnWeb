using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>A request the app cannot carry out; the middleware answers with <see cref="StatusCode"/> and the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A Mindbody write whose connection failed after the provider may have acted.</summary>
public class StudioUnknownOutcomeException : Exception
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null) : base(message, inner) { }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    /// <summary>ISO-8601 date-time with the studio's UTC offset.</summary>
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public long? TrainerId { get; set; }
    public string? TrainerName { get; set; }
}

public class StudioClassListResponse : BaseResponse
{
    public StudioClassListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    /// <summary>True when the list was cut short; call again from <see cref="NextOffset"/>'s page onwards is not needed - narrow the range.</summary>
    public bool Partial { get; set; }
    public int? NextOffset { get; set; }
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
}

public class StudioSlotListResponse : BaseResponse
{
    public StudioSlotListResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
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
    public bool TeachesClasses { get; set; }
    public bool TakesAppointments { get; set; }
}

public class StudioTrainerListResponse : BaseResponse
{
    public StudioTrainerListResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Partial { get; set; }
    public int? NextOffset { get; set; }
}

/// <summary>The details the studio asks of every new client; given with a shopper's first booking.</summary>
public class StudioClientProfile
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : BaseRequest
{
    public int ClassId { get; set; }
    public StudioClientProfile? Profile { get; set; }
}

public class AppointmentBookingRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    public long StaffId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset, as returned by the availability the shopper picked.</summary>
    public string? StartTime { get; set; }
    public StudioClientProfile? Profile { get; set; }
}

public class AdminClassBookingRequest : BaseRequest
{
    /// <summary>The shopper's eShop username.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse() { }
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    public long? TrainerId { get; set; }
    public int? SessionTypeId { get; set; }
}

public class StudioCancelResponse : BaseResponse
{
    public StudioCancelResponse(Guid correlationId) : base(correlationId) { }
    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
}
