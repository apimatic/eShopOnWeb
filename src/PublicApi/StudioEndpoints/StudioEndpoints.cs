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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioRun
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;

    public static string Identity(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StudioException(401, "The token does not identify a user.");
        }

        return name;
    }

    /// <summary>Runs one studio call within the request budget and answers 200 with its result.</summary>
    public static async Task<IResult> OkAsync<T>(MindbodyGateway gateway, HttpContext http,
        Func<CancellationToken, Task<T>> work)
        => Results.Ok(await gateway.BoundedAsync(work, http.RequestAborted));
}

/// <summary>List the studio's classes for a range of days</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio,
                    [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate) =>
                    await StudioRun.OkAsync(gateway, http, ct => studio.ListClassesAsync(fromDate, toDate, ct)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>List the times a session of a type can start</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio,
                    [FromQuery(Name = "sessionTypeId")] int? sessionTypeId,
                    [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate) =>
                {
                    if (sessionTypeId is null || fromDate is null || toDate is null)
                    {
                        throw StudioException.BadRequest("sessionTypeId, from and to are required.");
                    }

                    return await StudioRun.OkAsync(gateway, http,
                        ct => studio.ListSlotsAsync(sessionTypeId.Value, fromDate.Value, toDate.Value, ct));
                })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book a place in a class</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio, ClassBookingRequest request) =>
                {
                    var identity = StudioRun.Identity(http.User);
                    return await StudioRun.OkAsync(gateway, http, ct => studio.BookClassAsync(identity, request, ct));
                })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book a one-to-one session</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio,
                    AppointmentBookingRequest request) =>
                {
                    var identity = StudioRun.Identity(http.User);
                    return await StudioRun.OkAsync(gateway, http, ct => studio.BookAppointmentAsync(identity, request, ct));
                })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel one's own class booking</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio, long bookingId) =>
                {
                    var identity = StudioRun.Identity(http.User);
                    return await StudioRun.OkAsync(gateway, http, ct => studio.CancelClassBookingAsync(identity, bookingId, ct));
                })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel one's own one-to-one session</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio, long bookingId) =>
                {
                    var identity = StudioRun.Identity(http.User);
                    return await StudioRun.OkAsync(gateway, http,
                        ct => studio.CancelAppointmentBookingAsync(identity, bookingId, ct));
                })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>List every trainer with all their contact details (administrators)</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio) =>
                    await StudioRun.OkAsync(gateway, http, ct => studio.ListTrainersAsync(ct)))
            .Produces<System.Collections.Generic.List<StudioTrainerDto>>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Place a shopper in any class in the timetable (administrators)</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = StudioRun.Shopper)]
                async (HttpContext http, MindbodyGateway gateway, StudioService studio,
                    AdminClassBookingRequest request) =>
                    await StudioRun.OkAsync(gateway, http, ct => studio.AdminBookClassAsync(request, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
