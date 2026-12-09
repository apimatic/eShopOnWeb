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
    public const string Administrators = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT: its name claim.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new StudioException(401, "The token carries no user name.");
}

/// <summary>GET /api/studio/classes — classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(from, to, ct)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/slots — session start times per day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (int? sessionTypeId, int? sessionType, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                var type = sessionTypeId ?? sessionType;
                if (type is null) throw new StudioException(400, "'sessionTypeId' is required.");
                if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");
                return Results.Ok(await studio.ListSlotsAsync(type.Value, from.Value, to.Value, ct));
            })
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/class-bookings</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookClassAsync(StudioAuth.UserName(user), request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/appointment-bookings</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookAppointmentAsync(StudioAuth.UserName(user), request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/class-bookings/{bookingId}</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                if (!Guid.TryParse(bookingId, out var id)) throw new StudioException(404, "Booking not found.");
                return Results.Ok(await studio.CancelAsync(StudioAuth.UserName(user), id,
                    ApplicationCore.Entities.StudioAggregate.StudioBooking.KindClass, ct));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/appointment-bookings/{bookingId}</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                if (!Guid.TryParse(bookingId, out var id)) throw new StudioException(404, "Booking not found.");
                return Results.Ok(await studio.CancelAsync(StudioAuth.UserName(user), id,
                    ApplicationCore.Entities.StudioAggregate.StudioBooking.KindAppointment, ct));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/admin/trainers — administrators only.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Administrators, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioService studio, CancellationToken ct) => Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<StudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/admin/class-bookings — administrators only.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Administrators, AuthenticationSchemes = StudioAuth.Scheme)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookClassForShopperAsync(request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
