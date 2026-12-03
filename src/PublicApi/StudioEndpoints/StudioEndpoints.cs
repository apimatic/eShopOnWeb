using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared plumbing: who is calling, and turning "the app can't do that" into a 4xx with a reason.</summary>
internal static class StudioHttp
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public static string? CallerName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value;

    public static async Task<IResult> RunAsync(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioError(ex.Message), statusCode: ex.StatusCode);
        }
    }

    public static IResult Unauthenticated() => Results.Json(new StudioError("Sign in to use the studio."), statusCode: 401);
}

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.SCHEME)] async
            ([FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate,
             StudioService studio, CancellationToken ct) =>
                await StudioHttp.RunAsync(async () => Results.Ok(await studio.ListClassesAsync(fromDate, toDate, ct))))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start, per day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.SCHEME)] async
            ([FromQuery(Name = "sessionTypeId")] int? sessionTypeId, [FromQuery(Name = "from")] DateOnly? fromDate,
             [FromQuery(Name = "to")] DateOnly? toDate, StudioService studio, CancellationToken ct) =>
                await StudioHttp.RunAsync(async () => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, fromDate, toDate, ct))))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.SCHEME)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioHttp.CallerName(user);
                if (string.IsNullOrWhiteSpace(name)) return StudioHttp.Unauthenticated();
                return await StudioHttp.RunAsync(async () => Results.Ok(await studio.BookClassAsync(name, request, ct)));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.SCHEME)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioHttp.CallerName(user);
                if (string.IsNullOrWhiteSpace(name)) return StudioHttp.Unauthenticated();
                return await StudioHttp.RunAsync(async () => Results.Ok(await studio.BookAppointmentAsync(name, request, ct)));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.SCHEME)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioHttp.CallerName(user);
                if (string.IsNullOrWhiteSpace(name)) return StudioHttp.Unauthenticated();
                return await StudioHttp.RunAsync(async () =>
                    Results.Ok(await studio.CancelAsync(name, StudioBooking.CLASS, bookingId, ct)));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.SCHEME)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var name = StudioHttp.CallerName(user);
                if (string.IsNullOrWhiteSpace(name)) return StudioHttp.Unauthenticated();
                return await StudioHttp.RunAsync(async () =>
                    Results.Ok(await studio.CancelAsync(name, StudioBooking.APPOINTMENT, bookingId, ct)));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioHttp.SCHEME)] async
            ([FromQuery(Name = "includeInactive")] bool? includeInactive, StudioService studio, CancellationToken ct) =>
                await StudioHttp.RunAsync(async () => Results.Ok(await studio.ListTrainersAsync(includeInactive ?? false, ct))))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioHttp.SCHEME)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
                await StudioHttp.RunAsync(async () => Results.Ok(await studio.AdminBookClassAsync(request, ct))))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
