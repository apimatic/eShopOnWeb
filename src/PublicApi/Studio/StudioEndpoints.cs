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

/// <summary>
/// Runs a studio handler inside one total time budget and turns every failure into a 4xx/5xx with a reason.
/// The caller's identity is the JWT's name claim; nothing the caller sends can name someone else.
/// </summary>
public static class StudioHttp
{
    /// <summary>One deadline for the whole request, passed to every Mindbody call and every wait inside it.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static string? Identity(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static async Task<IResult> RunAsync(HttpContext http, bool write, Func<CancellationToken, Task<IResult>> handler)
    {
        // A write keeps going when the phone gives up, so its result is recorded for the app's retry.
        using var cts = write ? new CancellationTokenSource(Budget) : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        if (!write) cts.CancelAfter(Budget);
        try
        {
            return await handler(cts.Token);
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioError(ex.Status, ex.Message), statusCode: ex.Status);
        }
        catch (StudioAmbiguousWriteException)
        {
            return Results.Json(new StudioError(409, "The request is still being confirmed with the studio, try again shortly."), statusCode: 409);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new StudioError(503, "The studio service did not answer in time."), statusCode: 503);
        }
    }

    public static IResult Unauthenticated() => Results.Json(new StudioError(401, "Sign in first."), statusCode: 401);
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioHttp.RunAsync(http, false, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                StudioHttp.RunAsync(http, false, async ct => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, ClassBookingRequest request) =>
            {
                var identity = StudioHttp.Identity(user);
                if (identity is null) return Task.FromResult(StudioHttp.Unauthenticated());
                return StudioHttp.RunAsync(http, true, async ct =>
                {
                    var booking = await studio.BookClassAsync(identity, request.ClassId, request.Profile, admin: false, ct);
                    return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
                });
            })
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, AppointmentBookingRequest request) =>
            {
                var identity = StudioHttp.Identity(user);
                if (identity is null) return Task.FromResult(StudioHttp.Unauthenticated());
                return StudioHttp.RunAsync(http, true, async ct =>
                {
                    var booking = await studio.BookAppointmentAsync(identity, request, ct);
                    return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
                });
            })
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, long bookingId) =>
            {
                var identity = StudioHttp.Identity(user);
                if (identity is null) return Task.FromResult(StudioHttp.Unauthenticated());
                return StudioHttp.RunAsync(http, true, async ct => Results.Ok(await studio.CancelClassBookingAsync(identity, bookingId, ct)));
            })
            .Produces<CancelDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, long bookingId) =>
            {
                var identity = StudioHttp.Identity(user);
                if (identity is null) return Task.FromResult(StudioHttp.Unauthenticated());
                return StudioHttp.RunAsync(http, true, async ct => Results.Ok(await studio.CancelAppointmentAsync(identity, bookingId, ct)));
            })
            .Produces<CancelDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio) =>
                StudioHttp.RunAsync(http, false, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    return Task.FromResult(Results.Json(new StudioError(400, "'shopper' is required."), statusCode: 400));
                return StudioHttp.RunAsync(http, true, async ct =>
                {
                    var booking = await studio.BookClassAsync(request.Shopper.Trim(), request.ClassId, request.Profile, admin: true, ct);
                    return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
                });
            })
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
