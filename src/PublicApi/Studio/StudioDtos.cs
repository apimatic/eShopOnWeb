using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, long? StaffId, string? StaffName, int? SpotsLeft);

/// <summary>When <c>IsPartial</c> is true the list stopped early: ask again with <c>from = NextFrom</c>.</summary>
public record StudioClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes,
    bool IsPartial, DateOnly? NextFrom);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

/// <summary>When <c>IsPartial</c> is true the list stopped early: ask again with <c>from = NextFrom</c>.</summary>
public record StudioSlotListResponse(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Slots,
    bool IsPartial, DateOnly? NextFrom);

public record StudioTrainerDto(long Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, bool Active, bool ClassTeacher, bool AppointmentInstructor,
    string? Bio, string? ImageUrl);

/// <summary>When <c>IsPartial</c> is true the list stopped early: ask again with <c>offset = NextOffset</c>.</summary>
public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsPartial, int? NextOffset);

public record StudioBookingDto(long BookingId, string Kind, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? ClassId, int? SessionTypeId, long? StaffId);

/// <summary>The details the studio asks of every new client; required only with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest : StudioClientDetails
{
    /// <summary>The eShop user name (the shopper's login, normally an email) to place in the class.</summary>
    public string? ShopperUserName { get; set; }
    public int ClassId { get; set; }
}
