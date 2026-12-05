using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Runs one studio request inside the app's total time budget.</summary>
internal static class StudioRun
{
    public static async Task<T> Bounded<T>(StudioGateway gateway, HttpContext http, Func<CancellationToken, Task<T>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(gateway.Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw StudioException.Unavailable("The studio took too long to answer. Try again shortly.");
        }
    }

    public static string Identity(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name ?? string.Empty;
}

/// <summary>GET api/studio/classes</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateTime? from, DateTime? to, StudioService studio, StudioGateway gateway, HttpContext http) =>
                Results.Ok(await StudioRun.Bounded(gateway, http, ct => studio.ListClasses(from, to, ct))))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET api/studio/slots</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateTime? from, DateTime? to, StudioService studio, StudioGateway gateway, HttpContext http) =>
                Results.Ok(await StudioRun.Bounded(gateway, http, ct => studio.ListSlots(sessionTypeId, from, to, ct))))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST api/studio/class-bookings</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, StudioGateway gateway, HttpContext http) =>
                Results.Ok(await StudioRun.Bounded(gateway, http, ct => studio.BookClass(StudioRun.Identity(user), request, ct))))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST api/studio/appointment-bookings</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, StudioGateway gateway, HttpContext http) =>
                Results.Ok(await StudioRun.Bounded(gateway, http, ct => studio.BookAppointment(StudioRun.Identity(user), request, ct))))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE api/studio/class-bookings/{bookingId}</summary>
public class StudioCancelClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, StudioGateway gateway, HttpContext http) =>
            {
                await StudioRun.Bounded(gateway, http, async ct => { await studio.CancelClassBooking(StudioRun.Identity(user), bookingId, ct); return true; });
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE api/studio/appointment-bookings/{bookingId}</summary>
public class StudioCancelAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, StudioGateway gateway, HttpContext http) =>
            {
                await StudioRun.Bounded(gateway, http, async ct => { await studio.CancelAppointmentBooking(StudioRun.Identity(user), bookingId, ct); return true; });
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET api/studio/admin/trainers</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, StudioGateway gateway, HttpContext http) =>
                Results.Ok(await StudioRun.Bounded(gateway, http, ct => studio.ListTrainers(ct))))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST api/studio/admin/class-bookings</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioService studio, StudioGateway gateway, HttpContext http) =>
                Results.Ok(await StudioRun.Bounded(gateway, http, ct => studio.BookClassForShopper(request, ct))))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
