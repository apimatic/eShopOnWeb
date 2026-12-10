using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared plumbing: identity from the JWT, and one total deadline per request.</summary>
public static class StudioEndpointSupport
{
    public const string Tag = "StudioEndpoints";
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The signed-in shopper's eShop user name, taken from the JWT.</summary>
    public static string UserName(HttpContext ctx)
    {
        var name = ctx.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(401, "unauthenticated", "Sign in first.");
        return name;
    }

    /// <summary>
    /// Runs the work under the request's total budget. A write is not tied to the caller's connection: if the app
    /// gives up and retries, the work still finishes and records its outcome, and the retry finds it.
    /// </summary>
    public static async Task<IResult> RunAsync(HttpContext ctx, bool write, Func<CancellationToken, Task<IResult>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(write ? CancellationToken.None : ctx.RequestAborted);
        cts.CancelAfter(StudioGateway.RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested || write)
        {
            throw StudioException.Unavailable("The studio system took too long to answer.");
        }
    }
}

/// <summary>List the studio's classes for a range of days.</summary>
public class ListClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioEndpointSupport.RunAsync(ctx, write: false, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<ClassListResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>List the times a one-to-one session can start.</summary>
public class ListSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                StudioEndpointSupport.RunAsync(ctx, write: false, async ct => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .Produces<SlotListResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Book a place in a class.</summary>
public class BookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio, BookClassBody body) =>
                StudioEndpointSupport.RunAsync(ctx, write: true, async ct =>
                {
                    var (booking, created) = await studio.BookClassAsync(StudioEndpointSupport.UserName(ctx), body, ct);
                    // a repeat of a request that already worked answers with the same booking, still a success
                    return created
                        ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking)
                        : Results.Ok(booking);
                }))
            .Produces<BookingResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Book a one-to-one session.</summary>
public class BookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio, BookAppointmentBody body) =>
                StudioEndpointSupport.RunAsync(ctx, write: true, async ct =>
                {
                    var (booking, created) = await studio.BookAppointmentAsync(StudioEndpointSupport.UserName(ctx), body, ct);
                    return created
                        ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking)
                        : Results.Ok(booking);
                }))
            .Produces<BookingResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Cancel the caller's own class booking.</summary>
public class CancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio, long bookingId) =>
                StudioEndpointSupport.RunAsync(ctx, write: true, async ct =>
                {
                    await studio.CancelClassAsync(StudioEndpointSupport.UserName(ctx), bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Cancel the caller's own one-to-one session.</summary>
public class CancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio, long bookingId) =>
                StudioEndpointSupport.RunAsync(ctx, write: true, async ct =>
                {
                    await studio.CancelAppointmentAsync(StudioEndpointSupport.UserName(ctx), bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class ListTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioEndpointSupport.Admins, AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio) =>
                StudioEndpointSupport.RunAsync(ctx, write: false, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<TrainerListResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class AdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioEndpointSupport.Admins, AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio, AdminBookClassBody body) =>
                StudioEndpointSupport.RunAsync(ctx, write: true, async ct =>
                {
                    var (booking, created) = await studio.AdminBookClassAsync(body, ct);
                    return created
                        ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking)
                        : Results.Ok(booking);
                }))
            .Produces<BookingResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}
