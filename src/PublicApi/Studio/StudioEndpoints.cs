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
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Runs a studio request inside a total time budget and turns every failure into a 4xx/5xx with a reason.</summary>
internal static class StudioRunner
{
    /// <summary>What the caller waits at most; below the mobile app's own patience.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;

    public static async Task<IResult> RunAsync(HttpContext http, bool write, Func<CancellationToken, Task<IResult>> action)
    {
        // A write keeps going when the app gives up waiting (it re-sends): only reads follow the client's disconnect.
        using var cts = write
            ? new CancellationTokenSource(Budget)
            : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        if (!write) cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (StudioException ex)
        {
            return Fail(http, ex.Status, ex.Message, ex.RetryAfterSeconds);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested || write)
        {
            return Fail(http, 504, "The studio did not answer in time.", null);
        }
    }

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    private static IResult Fail(HttpContext http, int status, string message, int? retryAfter)
    {
        if (retryAfter is int s) http.Response.Headers["Retry-After"] = s.ToString();
        var body = new ErrorDetails { StatusCode = status, Message = message }.ToString();
        return Results.Text(body, "application/json", statusCode: status);
    }
}

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, string? from, string? to, StudioService studio) =>
                StudioRunner.RunAsync(http, false, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, int? sessionTypeId, string? from, string? to, StudioService studio) =>
                StudioRunner.RunAsync(http, false, async ct => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, ClassBookingRequest? request, StudioService studio) =>
                StudioRunner.RunAsync(http, true, async ct =>
                {
                    var user = StudioRunner.UserName(http.User) ?? throw new StudioException(401, "Sign in first.");
                    var (booking, created) = await studio.BookClassAsync(user, request ?? new ClassBookingRequest(), ct);
                    return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
                }))
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, AppointmentBookingRequest? request, StudioService studio) =>
                StudioRunner.RunAsync(http, true, async ct =>
                {
                    var user = StudioRunner.UserName(http.User) ?? throw new StudioException(401, "Sign in first.");
                    var (booking, created) = await studio.BookAppointmentAsync(user, request ?? new AppointmentBookingRequest(), ct);
                    return created ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
                }))
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, string bookingId, StudioService studio) =>
                StudioRunner.RunAsync(http, true, async ct =>
                {
                    var user = StudioRunner.UserName(http.User) ?? throw new StudioException(401, "Sign in first.");
                    if (!long.TryParse(bookingId, out var id)) throw new StudioException(404, "No such booking for you.");
                    await studio.CancelClassAsync(user, id, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, string bookingId, StudioService studio) =>
                StudioRunner.RunAsync(http, true, async ct =>
                {
                    var user = StudioRunner.UserName(http.User) ?? throw new StudioException(401, "Sign in first.");
                    if (!long.TryParse(bookingId, out var id)) throw new StudioException(404, "No such booking for you.");
                    await studio.CancelAppointmentAsync(user, id, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, StudioService studio) =>
                StudioRunner.RunAsync(http, false, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioRunner.Shopper)] (HttpContext http, AdminClassBookingRequest? request, StudioService studio) =>
                StudioRunner.RunAsync(http, true, async ct =>
                {
                    var (booking, created) = await studio.BookClassForShopperAsync(request ?? new AdminClassBookingRequest(), ct);
                    return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
                }))
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
