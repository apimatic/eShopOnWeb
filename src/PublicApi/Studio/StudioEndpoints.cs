using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioHttp
{
    public const string Shopper = "StudioEndpoints";

    /// <summary>Runs a feature; whatever the app cannot do is a 4xx with the reason.</summary>
    public static async Task<IResult> RunAsync<T>(StudioService studio, ILogger logger,
        Func<CancellationToken, Task<T>> feature, CancellationToken ct)
    {
        try
        {
            return Results.Ok(await studio.RunAsync(feature, ct));
        }
        catch (StudioException ex)
        {
            return Reject(ex.Status, ex.Message);
        }
        catch (UnknownOutcomeException ex)
        {
            logger.LogError(ex, "Studio outcome unknown and not settled");
            return Reject(424, "The studio did not confirm the request; it can be repeated safely.");
        }
    }

    public static IResult Reject(int status, string reason) =>
        Results.Json(new { status, reason }, statusCode: status, contentType: "application/problem+json");

    public static string? Caller(ClaimsPrincipal user) => user.Identity?.Name;
}

/// <summary>GET /api/studio/classes</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioService studio, ILogger<StudioClassListEndpoint> log, CancellationToken ct) =>
                await StudioHttp.RunAsync(studio, log, c => studio.ListClassesAsync(from, to, c), ct))
            .Produces<ClassListResponse>().WithTags(StudioHttp.Shopper);
    }
}

/// <summary>GET /api/studio/slots</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, ILogger<StudioSlotListEndpoint> log, CancellationToken ct) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    return StudioHttp.Reject(400, "'sessionTypeId', 'from' and 'to' are required.");
                return await StudioHttp.RunAsync(studio, log, c => studio.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, c), ct);
            })
            .Produces<SlotListResponse>().WithTags(StudioHttp.Shopper);
    }
}

/// <summary>POST /api/studio/class-bookings</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, ILogger<StudioClassBookingEndpoint> log, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (string.IsNullOrWhiteSpace(caller)) return StudioHttp.Reject(401, "Your identity could not be read from the token.");
                return await StudioHttp.RunAsync(studio, log, c => studio.BookClassAsync(caller, request, c), ct);
            })
            .Produces<BookingDto>().WithTags(StudioHttp.Shopper);
    }
}

/// <summary>POST /api/studio/appointment-bookings</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, ILogger<StudioAppointmentBookingEndpoint> log, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (string.IsNullOrWhiteSpace(caller)) return StudioHttp.Reject(401, "Your identity could not be read from the token.");
                return await StudioHttp.RunAsync(studio, log, c => studio.BookAppointmentAsync(caller, request, c), ct);
            })
            .Produces<BookingDto>().WithTags(StudioHttp.Shopper);
    }
}

/// <summary>DELETE /api/studio/class-bookings/{bookingId}</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, ILogger<StudioClassCancelEndpoint> log, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (string.IsNullOrWhiteSpace(caller)) return StudioHttp.Reject(401, "Your identity could not be read from the token.");
                return await StudioHttp.RunAsync(studio, log, c => studio.CancelClassAsync(caller, bookingId, c), ct);
            })
            .Produces<BookingDto>().WithTags(StudioHttp.Shopper);
    }
}

/// <summary>DELETE /api/studio/appointment-bookings/{bookingId}</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, ILogger<StudioAppointmentCancelEndpoint> log, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (string.IsNullOrWhiteSpace(caller)) return StudioHttp.Reject(401, "Your identity could not be read from the token.");
                return await StudioHttp.RunAsync(studio, log, c => studio.CancelAppointmentAsync(caller, bookingId, c), ct);
            })
            .Produces<BookingDto>().WithTags(StudioHttp.Shopper);
    }
}

/// <summary>GET /api/studio/admin/trainers</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, ILogger<StudioTrainerListEndpoint> log, CancellationToken ct) =>
                await StudioHttp.RunAsync(studio, log, c => studio.ListTrainersAsync(c), ct))
            .Produces<TrainerListResponse>().WithTags(StudioHttp.Shopper);
    }
}

/// <summary>POST /api/studio/admin/class-bookings</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioService studio, ILogger<StudioAdminClassBookingEndpoint> log, CancellationToken ct) =>
                await StudioHttp.RunAsync(studio, log, c => studio.AdminBookClassAsync(request, c), ct))
            .Produces<BookingDto>().WithTags(StudioHttp.Shopper);
    }
}
