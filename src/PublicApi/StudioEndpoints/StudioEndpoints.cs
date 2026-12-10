using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Studio bookings (classes and one-to-one sessions) backed by Mindbody.</summary>
public class StudioEndpoints : IEndpoint
{
    private const string Tag = "StudioEndpoints";
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = Jwt)] async (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.RunAsync(c => studio.ListClassesAsync(from, to, c), ct)))
            .Produces<StudioClassListResponse>().WithTags(Tag);

        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = Jwt)] async (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.RunAsync(c => studio.ListSlotsAsync(sessionTypeId, from, to, c), ct)))
            .Produces<StudioSlotListResponse>().WithTags(Tag);

        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] async (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var shopper = Shopper(user);
                var (booking, created) = await studio.RunAsync(c => studio.BookClassAsync(shopper, request, c), ct);
                return Booked(booking, created);
            })
            .Produces<StudioBookingDto>().WithTags(Tag);

        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] async (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var shopper = Shopper(user);
                var (booking, created) = await studio.RunAsync(c => studio.BookAppointmentAsync(shopper, request, c), ct);
                return Booked(booking, created);
            })
            .Produces<StudioBookingDto>().WithTags(Tag);

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] async (Guid bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var shopper = Shopper(user);
                return Results.Ok(await studio.RunAsync(c => studio.CancelAsync(shopper, bookingId, StudioBooking.ClassKind, c), ct));
            })
            .Produces<StudioBookingDto>().WithTags(Tag);

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] async (Guid bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var shopper = Shopper(user);
                return Results.Ok(await studio.RunAsync(c => studio.CancelAsync(shopper, bookingId, StudioBooking.AppointmentKind, c), ct));
            })
            .Produces<StudioBookingDto>().WithTags(Tag);

        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.RunAsync(c => studio.ListTrainersAsync(c), ct)))
            .Produces<StudioTrainerListResponse>().WithTags(Tag);

        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (AdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
            {
                var (booking, created) = await studio.RunAsync(c => studio.AdminBookClassAsync(request, c), ct);
                return Booked(booking, created);
            })
            .Produces<StudioBookingDto>().WithTags(Tag);
    }

    /// <summary>The studio identity of a shopper is the eShop user name the JWT carries.</summary>
    private static string Shopper(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token carries no user name.");

    // 201 for a new booking, 200 for a repeat of a completed one: both are successes for the app.
    private static IResult Booked(StudioBookingDto booking, bool created) =>
        created ? Results.Created($"api/studio/{booking.Kind}-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
}
