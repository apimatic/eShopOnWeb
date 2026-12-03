using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Who is calling: taken from the JWT only (name claim and role claim).</summary>
public record StudioCaller(string UserName, string ShopperKey, bool IsAdministrator)
{
    public static StudioCaller From(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException(401, "not-signed-in");
        return new StudioCaller(name, StudioService.NormaliseKey(name),
            user.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS));
    }
}

/// <summary>The details the studio asks of every new client, given with the first booking.</summary>
public record ClientProfileRequest
{
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? AddressLine1 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public DateOnly? BirthDate { get; init; }
    public string? MobilePhone { get; init; }
    public string? ReferredBy { get; init; }
    public int? HomeLocationId { get; init; }
}

public record ClassBookingBody
{
    public int ClassId { get; init; }
    public ClientProfileRequest? Profile { get; init; }
}

public record AppointmentBookingBody
{
    public int SessionTypeId { get; init; }
    public DateTimeOffset? StartTime { get; init; }
    public long? StaffId { get; init; }
    public int? LocationId { get; init; }
    public ClientProfileRequest? Profile { get; init; }
}

public record AdminClassBookingBody
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? Shopper { get; init; }
    public int ClassId { get; init; }
    public ClientProfileRequest? Profile { get; init; }
}

public record StudioLocationDto(int? Id, string? Name);
public record StudioTrainerDto(long? Id, string? DisplayName);

/// <summary>What a shopper sees of a class: nothing about who else is booked.</summary>
public record StudioClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    StudioLocationDto? Location, StudioTrainerDto? Trainer, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool IsPartial, DateOnly? ContinueFrom);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);
public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(Guid BookingId, string Kind, string Status, long TargetId,
    DateTimeOffset StartTime, DateTimeOffset EndTime, int? LocationId, long? TrainerId);

public record StudioTrainerDetailDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio,
    string? ImageUrl, bool? Active, string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country, bool? IsMale);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDetailDto> Trainers, int? Total, bool IsPartial, int? NextOffset);

/// <summary>Error body of every 4xx the studio endpoints answer.</summary>
public record StudioErrorDto(string Reason, string? Message, string CorrelationId);
