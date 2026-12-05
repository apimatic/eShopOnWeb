using System;
using System.Net;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT only, never from the request body.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new StudioException(HttpStatusCode.Unauthorized, "The token carries no user name.");
}

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (DateOnly? from, DateOnly? to, StudioCatalogService catalog, CancellationToken ct) =>
                Results.Ok(await catalog.ListClassesAsync(from, to, ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start, per day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioCatalogService catalog, CancellationToken ct) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    throw new StudioException(HttpStatusCode.BadRequest, "sessionTypeId, from and to are required.");
                return Results.Ok(await catalog.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct));
            })
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.BookClassAsync(StudioAuth.UserName(user), request.ClassId, request, admin: false, ct)))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.BookAppointmentAsync(StudioAuth.UserName(user), request, ct)))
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
            {
                await bookings.CancelAsync(StudioAuth.UserName(user), bookingId, StudioBooking.ClassKind, ct);
                return Results.NoContent();
            })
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
            {
                await bookings.CancelAsync(StudioAuth.UserName(user), bookingId, StudioBooking.AppointmentKind, ct);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioCatalogService catalog, CancellationToken ct) =>
                Results.Ok(await catalog.ListTrainersAsync(ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async
            (AdminClassBookingRequest request, StudioBookingService bookings, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    throw new StudioException(HttpStatusCode.BadRequest, "shopper is required.");
                return Results.Ok(await bookings.BookClassAsync(request.Shopper, request.ClassId, null, admin: true, ct));
            })
            .WithTags("StudioEndpoints");
    }
}
