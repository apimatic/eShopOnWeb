using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new StudioException(401, "The token does not identify a user.");
}

public class StudioBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, one of the times the slots endpoint returned.</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? TrainerId { get; set; }
}

public class StudioAdminBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (DateOnly? from, DateOnly? to, ClaimsPrincipal user, StudioReadService reads, StudioBookingService bookings, CancellationToken ct) =>
            {
                var clientId = await bookings.FindClientIdAsync(StudioAuth.UserName(user), ct);
                return Results.Ok(await reads.GetClassesAsync(from, to, clientId, ct));
            })
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioReadService reads, CancellationToken ct) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    throw new StudioException(400, "sessionTypeId, from and to are all required.");
                return Results.Ok(await reads.GetSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct));
            })
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.BookClassAsync(StudioAuth.UserName(user), request.ClassId, request, adminForShopper: false, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.BookAppointmentAsync(StudioAuth.UserName(user), request.SessionTypeId, request.LocationId,
                    request.StartTime, request.TrainerId, request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (Guid bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.CancelAsync(StudioAuth.UserName(user), bookingId, "class", ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (Guid bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.CancelAsync(StudioAuth.UserName(user), bookingId, "appointment", ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioReadService reads, CancellationToken ct) =>
                Results.Ok(await reads.GetTrainersAsync(ct)))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioAdminBookingRequest request, StudioBookingService bookings, Microsoft.AspNetCore.Identity.UserManager<Microsoft.eShopWeb.Infrastructure.Identity.ApplicationUser> users, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    throw new StudioException(400, "shopper is required.");
                var shopper = await users.FindByNameAsync(request.Shopper)
                    ?? throw new StudioException(404, "Unknown shopper.");
                return Results.Ok(await bookings.BookClassAsync(shopper.UserName!, request.ClassId, null, adminForShopper: true, ct));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
