using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public sealed class StudioProfileRequest
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    // The eShop identity holds no names; these are optional.
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    /// <summary>Only needed when the eShop user name is not an e-mail address.</summary>
    public string? Email { get; set; }
}

public sealed class ClassBookingRequest
{
    public int? ClassId { get; set; }
    public StudioProfileRequest? Profile { get; set; }
}

public sealed class AppointmentBookingRequest
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public string? StartTime { get; set; }
    public StudioProfileRequest? Profile { get; set; }
}

public sealed class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public sealed record StudioList<T>(IReadOnlyList<T> Items, bool Partial);

public sealed record StudioClassItem(
    int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public sealed record StudioSlotItem(string StartTime, string EndTime);

public sealed record StudioBookingResult(string BookingId, string Kind, string StartTime, string EndTime, int? ClassId, int? SessionTypeId, int? LocationId, long? StaffId);

public sealed record StudioTrainer(
    long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    string? Bio, string? ImageUrl, bool? ClassTeacher, bool? AppointmentInstructor);
