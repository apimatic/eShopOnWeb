using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Book a place in a class. The first booking also carries the new-client details.</summary>
public class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

/// <summary>Book a one-to-one session. The first booking also carries the new-client details.</summary>
public class AppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public sealed record StudioCancelResponse(string Kind, long BookingId, bool Cancelled);

internal static class BookingResults
{
    public static IResult From(BookingOutcome outcome, string route) => outcome.Created
        ? Results.Created($"{route}/{outcome.Booking.BookingId}", outcome.Booking)
        : Results.Ok(outcome.Booking); // a repeated request gets the same success
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                ClassBookingRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                if (request.ClassId is null) throw StudioException.BadRequest("classId is required.");
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);
                var user = await StudioEndpointSupport.CurrentUserAsync(principal, users);
                var outcome = await bookings.BookClassAsync(user, request.ClassId.Value, request, admin: false, cts.Token);
                return BookingResults.From(outcome, "api/studio/class-bookings");
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                AppointmentBookingRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                if (request.SessionTypeId is null || request.LocationId is null || request.StaffId is null || request.StartTime is null)
                    throw StudioException.BadRequest("sessionTypeId, locationId, staffId and startTime are required.");
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);
                var user = await StudioEndpointSupport.CurrentUserAsync(principal, users);
                var outcome = await bookings.BookAppointmentAsync(user, request.SessionTypeId.Value, request.LocationId.Value,
                    request.StaffId.Value, request.StartTime.Value, request, cts.Token);
                return BookingResults.From(outcome, "api/studio/appointment-bookings");
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                long bookingId, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);
                var user = await StudioEndpointSupport.CurrentUserAsync(principal, users);
                await bookings.CancelAsync(StudioBookingService.ClassKind, bookingId, user.Id, cts.Token);
                return Results.Ok(new StudioCancelResponse(StudioBookingService.ClassKind, bookingId, true));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                long bookingId, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);
                var user = await StudioEndpointSupport.CurrentUserAsync(principal, users);
                await bookings.CancelAsync(StudioBookingService.AppointmentKind, bookingId, user.Id, cts.Token);
                return Results.Ok(new StudioCancelResponse(StudioBookingService.AppointmentKind, bookingId, true));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}
