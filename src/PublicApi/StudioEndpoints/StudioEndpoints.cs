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
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT, never from the request.</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(StatusCodes.Status401Unauthorized, "The token carries no user name.");
}

/// <summary>Lists the studio's classes a shopper can attend (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(from, to, ct)))
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (int sessionTypeId, DateOnly from, DateOnly to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<ListSessionSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a place in a class. A repeated request returns the same success.</summary>
public class StudioClassBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookClassAsync(StudioAuth.Buyer(user), request, ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a one-to-one session. A repeated request returns the same success.</summary>
public class StudioAppointmentBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookAppointmentAsync(StudioAuth.Buyer(user), request, ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelClassBookingAsync(StudioAuth.Buyer(user), bookingId, ct)))
            .Produces<CancelStudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelAppointmentBookingAsync(StudioAuth.Buyer(user), bookingId, ct)))
            .Produces<CancelStudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] async
            (StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<ListStudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class on the timetable.</summary>
public class StudioAdminClassBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.AdminBookClassAsync(request, ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
