using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

// All times are ISO-8601 date-times with the studio's UTC offset.

public record StudioLocationDto(int? Id, string? Name);

public record StudioClassDto(
    int Id,
    string? Name,
    string? Description,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    StudioLocationDto? Location,
    string? Trainer,
    int? SpotsLeft);

public class ListClassesResponse : BaseResponse
{
    public ListClassesResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when a cap stopped the walk before every class in the range was read.</summary>
    public bool IsTruncated { get; set; }
    public int? TotalResults { get; set; }
    public int ReturnedCount { get; set; }
}

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public class ListSlotsResponse : BaseResponse
{
    public ListSlotsResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool IsTruncated { get; set; }
    public int ReturnedCount { get; set; }
}

/// <summary>Everything a new studio client is asked for. Only read on a shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>Date of birth, <c>yyyy-MM-dd</c>.</summary>
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class BookClassRequest : BaseRequest
{
    public int ClassId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class BookAppointmentRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>When the session starts: ISO-8601 date-time with an offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a particular trainer.</summary>
    public long? StaffId { get; set; }
    /// <summary>Optional: a particular location.</summary>
    public int? LocationId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class AdminBookClassRequest : BaseRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class BookingResponse : BaseResponse
{
    public BookingResponse(Guid correlationId) : base(correlationId) { }
    public long BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country,
    string? Bio, string? ImageUrl, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor, bool? IsMale);

public class ListTrainersResponse : BaseResponse
{
    public ListTrainersResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool IsTruncated { get; set; }
    public int? TotalResults { get; set; }
}

/// <summary>What a booking looks like once found or written.</summary>
public sealed record BookingRecord(long Id, int? ClassId, int? SessionTypeId, DateTimeOffset Start, DateTimeOffset End);
