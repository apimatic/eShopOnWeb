using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Runs a studio call under one deadline and turns refusals into 4xx/5xx answers with a reason.</summary>
public static class StudioHttp
{
    /// <summary>Covers every Mindbody call of a request (token, lookups and the write).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public const string Shopper = "Bearer";

    public static async Task<IResult> Run(HttpContext http, Func<CancellationToken, Task<object>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return Results.Ok(await body(cts.Token));
        }
        catch (StudioException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message, correlationId = http.TraceIdentifier },
                statusCode: ex.StatusCode);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new { statusCode = 504, message = "The request took too long.", correlationId = http.TraceIdentifier },
                statusCode: 504);
        }
    }
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                DateOnly? from, DateOnly? to) =>
                StudioHttp.Run(http, async ct => await studio.ListClasses(from, to, http.TraceIdentifier, ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session can start.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                StudioHttp.Run(http, async ct => await studio.ListSlots(sessionTypeId, from, to, http.TraceIdentifier, ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                ClassBookingRequest request) =>
                StudioHttp.Run(http, async ct =>
                {
                    var user = await studio.CallerAsync(http.User.Identity?.Name);
                    return await studio.BookClass(user, request.ClassId, request, false, ct);
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                AppointmentBookingRequest request) =>
                StudioHttp.Run(http, async ct =>
                {
                    var user = await studio.CallerAsync(http.User.Identity?.Name);
                    return await studio.BookAppointment(user, request.SessionTypeId, request.StartTime, request, ct);
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                long bookingId) =>
                StudioHttp.Run(http, async ct =>
                {
                    var user = await studio.CallerAsync(http.User.Identity?.Name);
                    return await studio.CancelClass(user, bookingId, ct);
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                long bookingId) =>
                StudioHttp.Run(http, async ct =>
                {
                    var user = await studio.CallerAsync(http.User.Identity?.Name);
                    return await studio.CancelAppointment(user, bookingId, ct);
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk view of every trainer with their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, bool? includeInactive) =>
                StudioHttp.Run(http, async ct => await studio.ListTrainers(includeInactive ?? false, http.TraceIdentifier, ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk booking of a shopper into any class on the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
                StudioHttp.Run(http, async ct =>
                    await studio.BookClassForShopper(request.ShopperUserName ?? request.Shopper, request.ClassId, request, ct)))
            .WithTags("StudioEndpoints");
    }
}
