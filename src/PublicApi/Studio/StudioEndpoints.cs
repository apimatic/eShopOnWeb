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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Shared plumbing for the studio endpoints: the per-request time budget and the caller's identity.</summary>
public static class StudioEndpointSupport
{
    /// <summary>
    /// Total time one request may spend, across every Mindbody call it makes. The SDK's own timeout bounds a
    /// single attempt only, so this is the bound the mobile app actually experiences.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static async Task<IResult> RunAsync(Func<CancellationToken, Task<IResult>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time; please try again.");
        }
    }

    public static string Owner(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "You must be signed in.");
}

/// <summary>List the studio's classes for a range of days.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (DateOnly? from, DateOnly? to, StudioQueryService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c => Results.Ok(await svc.ListClassesAsync(from, to, c)), ct))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>List the times a session of a type can start, per day.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioQueryService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c => Results.Ok(await svc.ListSlotsAsync(sessionTypeId, from, to, c)), ct))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (ClassBookingRequest request, ClaimsPrincipal user, StudioBookingService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c =>
                        Results.Ok(await svc.BookClassAsync(StudioEndpointSupport.Owner(user), request, c)), ct))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (AppointmentBookingRequest request, ClaimsPrincipal user, StudioBookingService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c =>
                        Results.Ok(await svc.BookAppointmentAsync(StudioEndpointSupport.Owner(user), request, c)), ct))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId:guid}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (Guid bookingId, ClaimsPrincipal user, StudioBookingService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c =>
                    {
                        await svc.CancelAsync(StudioEndpointSupport.Owner(user),
                            ApplicationCore.Entities.StudioAggregate.StudioBooking.KindClass, bookingId, c);
                        return Results.NoContent();
                    }, ct))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId:guid}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (Guid bookingId, ClaimsPrincipal user, StudioBookingService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c =>
                    {
                        await svc.CancelAsync(StudioEndpointSupport.Owner(user),
                            ApplicationCore.Entities.StudioAggregate.StudioBooking.KindAppointment, bookingId, c);
                        return Results.NoContent();
                    }, ct))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (StudioQueryService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c => Results.Ok(await svc.ListTrainersAsync(c)), ct))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (AdminClassBookingRequest request, StudioBookingService svc, CancellationToken ct) =>
                    StudioEndpointSupport.RunAsync(async c => Results.Ok(await svc.BookClassForShopperAsync(request, c)), ct))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }
}
