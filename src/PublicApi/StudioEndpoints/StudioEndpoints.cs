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

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Runs a studio request inside one total time budget and answers a refusal as a 4xx with a reason.</summary>
public static class StudioEndpointRunner
{
    /// <summary>What the mobile app gets, whatever the provider does; enforced for every Mindbody call and claim wait.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (StudioException ex)
        {
            if (ex.Status == 503) http.Response.Headers.RetryAfter = "5";
            return Results.Json(new StudioError(ex.Message, ex.Code), statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            http.Response.Headers.RetryAfter = "5";
            return Results.Json(new StudioError("The studio system did not answer in time. Please try again.", "studio_timeout"), statusCode: 503);
        }
    }

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    public static IResult Unauthenticated() =>
        Results.Json(new StudioError("Sign in to use the studio.", "unauthenticated"), statusCode: 401);

    public static IResult Created(string json) => Results.Text(json, "application/json", statusCode: 201);
}

/// <summary>GET /api/studio/classes</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, DateOnly? from, DateOnly? to, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/slots</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/class-bookings</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, BookClassRequest request, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                    StudioEndpointRunner.UserName(user) is { } name
                        ? StudioEndpointRunner.Created(await studio.BookClassAsync(name, request, ct))
                        : StudioEndpointRunner.Unauthenticated()))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/appointment-bookings</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, BookAppointmentRequest request, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                    StudioEndpointRunner.UserName(user) is { } name
                        ? StudioEndpointRunner.Created(await studio.BookAppointmentAsync(name, request, ct))
                        : StudioEndpointRunner.Unauthenticated()))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/class-bookings/{bookingId}</summary>
public class StudioCancelClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, long bookingId, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                {
                    if (StudioEndpointRunner.UserName(user) is not { } name) return StudioEndpointRunner.Unauthenticated();
                    await studio.CancelClassBookingAsync(name, bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/appointment-bookings/{bookingId}</summary>
public class StudioCancelAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, long bookingId, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                {
                    if (StudioEndpointRunner.UserName(user) is not { } name) return StudioEndpointRunner.Unauthenticated();
                    await studio.CancelAppointmentBookingAsync(name, bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/admin/trainers (administrators)</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/admin/class-bookings (administrators)</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, AdminBookClassRequest request, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                    StudioEndpointRunner.Created(await studio.AdminBookClassAsync(request.Shopper ?? string.Empty, request.ClassId, ct))))
            .WithTags("StudioEndpoints");
    }
}
