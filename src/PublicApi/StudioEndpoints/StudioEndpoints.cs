using System;
using System.Globalization;
using System.Security.Claims;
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

internal static class StudioEndpointHelpers
{
    public const string Tag = "StudioEndpoints";

    /// <summary>The shopper's identity is the user name in the JWT; it is never taken from a request body.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new StudioException(401, "The token carries no user name.");

    public static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        if (DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date such as 2030-01-31.");
    }

    public static long ParseBookingId(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw StudioException.NotFound("Booking not found.");
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioCatalogService catalog, CancellationToken ct) =>
            {
                var classes = await catalog.GetClassesAsync(
                    StudioEndpointHelpers.ParseDate(from, nameof(from)), StudioEndpointHelpers.ParseDate(to, nameof(to)), ct);
                return Results.Ok(classes);
            })
            .WithTags(StudioEndpointHelpers.Tag);
    }
}

/// <summary>Lists the times a session of one type can start, day by day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? sessionTypeId, string? sessionType, string? from, string? to, StudioCatalogService catalog, CancellationToken ct) =>
            {
                var typeText = sessionTypeId ?? sessionType;
                if (!int.TryParse(typeText, NumberStyles.None, CultureInfo.InvariantCulture, out var typeId) || typeId <= 0)
                    throw StudioException.BadRequest("sessionTypeId is required and must be a number.");
                var start = StudioEndpointHelpers.ParseDate(from, nameof(from)) ?? throw StudioException.BadRequest("'from' is required.");
                var end = StudioEndpointHelpers.ParseDate(to, nameof(to)) ?? throw StudioException.BadRequest("'to' is required.");
                return Results.Ok(await catalog.GetSlotsAsync(typeId, start, end, ct));
            })
            .WithTags(StudioEndpointHelpers.Tag);
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioClassBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                var result = await bookings.BookClassAsync(StudioEndpointHelpers.UserName(user), request, ct);
                return result.Created
                    ? Results.Created($"api/studio/class-bookings/{result.Booking.BookingId}", result.Booking)
                    : Results.Ok(result.Booking);
            })
            .WithTags(StudioEndpointHelpers.Tag);
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                var result = await bookings.BookAppointmentAsync(StudioEndpointHelpers.UserName(user), request, ct);
                return result.Created
                    ? Results.Created($"api/studio/appointment-bookings/{result.Booking.BookingId}", result.Booking)
                    : Results.Ok(result.Booking);
            })
            .WithTags(StudioEndpointHelpers.Tag);
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.CancelClassAsync(StudioEndpointHelpers.UserName(user), StudioEndpointHelpers.ParseBookingId(bookingId), ct)))
            .WithTags(StudioEndpointHelpers.Tag);
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
                Results.Ok(await bookings.CancelAppointmentAsync(StudioEndpointHelpers.UserName(user), StudioEndpointHelpers.ParseBookingId(bookingId), ct)))
            .WithTags(StudioEndpointHelpers.Tag);
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioCatalogService catalog, CancellationToken ct) => Results.Ok(await catalog.GetTrainersAsync(ct)))
            .WithTags(StudioEndpointHelpers.Tag);
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingRequest request, StudioBookingService bookings, CancellationToken ct) =>
            {
                var result = await bookings.AdminBookClassAsync(request, ct);
                return result.Created
                    ? Results.Created($"api/studio/class-bookings/{result.Booking.BookingId}", result.Booking)
                    : Results.Ok(result.Booking);
            })
            .WithTags(StudioEndpointHelpers.Tag);
    }
}
