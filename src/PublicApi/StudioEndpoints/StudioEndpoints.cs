using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioRoute
{
    public const string JWT = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string TAG = "StudioEndpoints";

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string? UserName(ClaimsPrincipal principal) => principal.FindFirstValue(ClaimTypes.Name);

    /// <summary>One total budget for the whole request; every failure is a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(StudioService.Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (StudioException ex)
        {
            return Reason(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Reason(503, "The studio system did not answer in time; try again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Studio").LogError(ex, "Studio request failed");
            return Reason(503, "The studio could not carry out the request right now.");
        }
    }

    public static IResult Reason(int status, string message)
        => Results.Json(new { statusCode = status, message }, statusCode: status);

    public static IResult NoUser() => Reason(401, "The token carries no user name.");
}

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioRoute.Run(http, async ct => Results.Ok(await studio.ListClasses(from, to, ct))))
            .Produces<StudioClassListResponse>()
            .WithTags(StudioRoute.TAG);
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                StudioRoute.Run(http, async ct => Results.Ok(await studio.ListSlots(sessionTypeId, from, to, ct))))
            .Produces<StudioSlotListResponse>()
            .WithTags(StudioRoute.TAG);
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio, ClaimsPrincipal principal, ClassBookingRequest request) =>
                StudioRoute.Run(http, async ct =>
                {
                    var user = StudioRoute.UserName(principal);
                    if (user == null) return StudioRoute.NoUser();
                    var (booking, created) = await studio.BookClass(user, request, ct);
                    return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
                }))
            .Produces<StudioBookingDto>(201)
            .WithTags(StudioRoute.TAG);
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio, ClaimsPrincipal principal, AppointmentBookingRequest request) =>
                StudioRoute.Run(http, async ct =>
                {
                    var user = StudioRoute.UserName(principal);
                    if (user == null) return StudioRoute.NoUser();
                    var (booking, created) = await studio.BookAppointment(user, request, ct);
                    return created ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
                }))
            .Produces<StudioBookingDto>(201)
            .WithTags(StudioRoute.TAG);
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio, ClaimsPrincipal principal, long bookingId) =>
                StudioRoute.Run(http, async ct =>
                {
                    var user = StudioRoute.UserName(principal);
                    if (user == null) return StudioRoute.NoUser();
                    await studio.CancelBooking(user, ApplicationCore.Entities.StudioAggregate.StudioBooking.CLASS, bookingId, ct);
                    return Results.Ok(new StudioCancelDto(bookingId, "class", "cancelled"));
                }))
            .Produces<StudioCancelDto>()
            .WithTags(StudioRoute.TAG);
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio, ClaimsPrincipal principal, long bookingId) =>
                StudioRoute.Run(http, async ct =>
                {
                    var user = StudioRoute.UserName(principal);
                    if (user == null) return StudioRoute.NoUser();
                    await studio.CancelBooking(user, ApplicationCore.Entities.StudioAggregate.StudioBooking.APPOINTMENT, bookingId, ct);
                    return Results.Ok(new StudioCancelDto(bookingId, "appointment", "cancelled"));
                }))
            .Produces<StudioCancelDto>()
            .WithTags(StudioRoute.TAG);
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioRoute.ADMIN, AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio) =>
                StudioRoute.Run(http, async ct => Results.Ok(await studio.ListTrainers(ct))))
            .Produces<StudioTrainerListResponse>()
            .WithTags(StudioRoute.TAG);
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioRoute.ADMIN, AuthenticationSchemes = StudioRoute.JWT)] (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
                StudioRoute.Run(http, async ct =>
                {
                    var (booking, created) = await studio.BookClassForShopper(request.Shopper ?? string.Empty, request.ClassId, ct);
                    return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
                }))
            .Produces<StudioBookingDto>(201)
            .WithTags(StudioRoute.TAG);
    }
}
