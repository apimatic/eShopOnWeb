using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointHelpers
{
    public const string TAG = "StudioEndpoints";
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string JWT = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new StudioException(401, "The token carries no user name.");
}

/// <summary>List studio classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(c => studio.ListClassesAsync(from, to, Guid.NewGuid(), c), ct)))
            .Produces<StudioClassListResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>List the times a one-to-one session can start.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                if (sessionTypeId == null) throw new StudioException(400, "sessionTypeId is required.");
                if (from == null || to == null) throw new StudioException(400, "from and to are required.");
                return Results.Ok(await studio.BoundedAsync(c => studio.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, Guid.NewGuid(), c), ct));
            })
            .Produces<StudioSlotListResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Book a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (StudioClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioEndpointHelpers.UserName(user);
                return Results.Ok(await studio.BoundedAsync(c => studio.BookClassAsync(name, request, false, Guid.NewGuid(), c), ct));
            })
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Book a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioEndpointHelpers.UserName(user);
                return Results.Ok(await studio.BoundedAsync(c => studio.BookAppointmentAsync(name, request, Guid.NewGuid(), c), ct));
            })
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Cancel the caller's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioEndpointHelpers.UserName(user);
                return Results.Ok(await studio.BoundedAsync(c => studio.CancelClassBookingAsync(name, bookingId, Guid.NewGuid(), c), ct));
            })
            .Produces<StudioCancelResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Cancel the caller's own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioEndpointHelpers.UserName(user);
                return Results.Ok(await studio.BoundedAsync(c => studio.CancelAppointmentBookingAsync(name, bookingId, Guid.NewGuid(), c), ct));
            })
            .Produces<StudioCancelResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioEndpointHelpers.ADMIN, AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(c => studio.ListTrainersAsync(Guid.NewGuid(), c), ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioEndpointHelpers.ADMIN, AuthenticationSchemes = StudioEndpointHelpers.JWT)] async
            (StudioAdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "shopper is required.");
                return Results.Ok(await studio.BoundedAsync(c => studio.BookClassAsync(request.Shopper.Trim(),
                    new StudioClassBookingRequest { ClassId = request.ClassId }, true, Guid.NewGuid(), c), ct));
            })
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointHelpers.TAG);
    }
}
