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

internal static class StudioEndpointHelpers
{
    public const string TAG = "StudioEndpoints";
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token does not identify a user.");
}

/// <summary>Lists the classes shoppers can attend (default: today and the following 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (string? from, string? to, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(StudioEndpointHelpers.UserName(user), from, to, ct)))
            .Produces<StudioListResponse<StudioClassDto>>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Lists the times a one-to-one session can start, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (int? sessionTypeId, int? sessionType, string? from, string? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListSlotsAsync(sessionTypeId ?? sessionType, from, to, ct)))
            .Produces<StudioListResponse<StudioSlotDto>>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookClassAsync(StudioEndpointHelpers.UserName(user), request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookAppointmentAsync(StudioEndpointHelpers.UserName(user), request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Cancels the caller's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelClassBookingAsync(StudioEndpointHelpers.UserName(user), bookingId, ct)))
            .Produces<StudioCancelDto>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Cancels the caller's own one-to-one session booking.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelAppointmentBookingAsync(StudioEndpointHelpers.UserName(user), bookingId, ct)))
            .Produces<StudioCancelDto>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<StudioListResponse<StudioTrainerDto>>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Front-desk booking of a shopper into any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointHelpers.SCHEME)] async
            (AdminClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.AdminBookClassAsync(StudioEndpointHelpers.UserName(user), request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}
