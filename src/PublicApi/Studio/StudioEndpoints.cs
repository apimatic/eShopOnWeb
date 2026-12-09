using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Shared plumbing of the studio endpoints: one time budget per request (the mobile app resends when it
/// hears nothing) and one translation of failures into a 4xx/5xx with a reason.
/// </summary>
internal static class StudioRunner
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static string UserName(ClaimsPrincipal user)
        => user.Identity?.Name ?? throw StudioException.BadRequest("The token carries no user name.");

    public static async Task<IResult> RunAsync(HttpContext http, Func<Guid, CancellationToken, Task<IResult>> action)
    {
        var correlationId = Guid.NewGuid();
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("StudioEndpoints");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(correlationId, cts.Token);
        }
        catch (StudioException ex)
        {
            logger.LogInformation("{Method} {Path} refused with {Status}: {Reason} ({CorrelationId})",
                http.Request.Method, http.Request.Path, ex.StatusCode, ex.Message, correlationId);
            return Failure(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            logger.LogWarning("{Method} {Path} ran out of time ({CorrelationId})", http.Request.Method, http.Request.Path, correlationId);
            return Failure(504, "The studio did not answer in time. Please try again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "{Method} {Path} failed ({CorrelationId})", http.Request.Method, http.Request.Path, correlationId);
            return Failure(500, "Something went wrong. Please try again.");
        }
    }

    private static IResult Failure(int status, string message)
        => Results.Content(new ErrorDetails { StatusCode = status, Message = message }.ToString(), "application/json", statusCode: status);
}

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>Lists the studio's classes for a range of days.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(await studio.ListClassesAsync(id, from, to, ct))))
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session can start, day by day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio, int sessionTypeId, DateOnly from, DateOnly to) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(await studio.ListSlotsAsync(id, sessionTypeId, from, to, ct))))
            .Produces<ListSessionSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio, ClaimsPrincipal user, ClassBookingRequest request) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(
                    await studio.BookClassAsync(id, StudioRunner.UserName(user), request.ClassId, request, staff: false, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio, ClaimsPrincipal user, AppointmentBookingRequest request) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(
                    await studio.BookAppointmentAsync(id, StudioRunner.UserName(user), request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio, ClaimsPrincipal user, string bookingId) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(
                    await studio.CancelClassBookingAsync(id, StudioRunner.UserName(user), bookingId, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio, ClaimsPrincipal user, string bookingId) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(
                    await studio.CancelAppointmentBookingAsync(id, StudioRunner.UserName(user), bookingId, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(await studio.ListTrainersAsync(id, ct))))
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
                StudioRunner.RunAsync(http, async (id, ct) => Results.Ok(await studio.BookClassForShopperAsync(id, request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
