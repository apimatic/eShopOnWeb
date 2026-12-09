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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs a studio request under one Mindbody time budget shared by all the calls it makes.</summary>
    public static async Task<IResult> RunAsync(MindbodyGateway gw, CancellationToken aborted, Func<CancellationToken, Task<IResult>> action)
    {
        using var budget = gw.NewBudget(aborted);
        return await action(budget.Token);
    }

    public static DateOnly? ParseDay(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"'{name}' must be a date formatted yyyy-MM-dd.");
    }

    /// <summary>An ISO-8601 date-time that states its UTC offset (Z or +hh:mm).</summary>
    public static DateTimeOffset ParseInstant(string? value)
    {
        const string message = "'startTime' must be an ISO-8601 date-time with a UTC offset.";
        if (string.IsNullOrWhiteSpace(value) || value.Length < 20) throw new StudioException(400, message);
        var tail = value[19..];
        var hasOffset = value.EndsWith('Z') || tail.Contains('+') || tail.Contains('-');
        if (!hasOffset || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result))
            throw new StudioException(400, message);
        return result;
    }
}

public record ClassBookingRequest(int? ClassId, StudioProfile? Profile);
public record AppointmentBookingRequest(int? SessionTypeId, string? StartTime, long? StaffId, StudioProfile? Profile);
public record AdminClassBookingRequest(string? Shopper, int? ClassId);

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async
            (string? from, string? to, StudioQueries queries, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c =>
                    Results.Ok(await queries.ListClassesAsync(StudioHttp.ParseDay(from, "from"), StudioHttp.ParseDay(to, "to"), c))))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the start times of a session type over a range of days.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async
            (int? sessionTypeId, string? from, string? to, StudioQueries queries, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c =>
                {
                    if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
                    var f = StudioHttp.ParseDay(from, "from") ?? throw new StudioException(400, "'from' is required (yyyy-MM-dd).");
                    var t = StudioHttp.ParseDay(to, "to") ?? throw new StudioException(400, "'to' is required (yyyy-MM-dd).");
                    return Results.Ok(await queries.ListSlotsAsync(sessionTypeId.Value, f, t, c));
                }))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async
            (ClassBookingRequest request, ClaimsPrincipal principal, StudioBookings bookings, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c =>
                {
                    if (request?.ClassId is null) throw new StudioException(400, "'classId' is required.");
                    var user = await bookings.RequireUserAsync(principal.Identity?.Name);
                    var booking = await bookings.BookClassAsync(user, request.ClassId.Value, request.Profile, staff: false, c);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal principal, StudioBookings bookings, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c =>
                {
                    if (request?.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
                    var start = StudioHttp.ParseInstant(request.StartTime);
                    var user = await bookings.RequireUserAsync(principal.Identity?.Name);
                    var booking = await bookings.BookAppointmentAsync(user, request.SessionTypeId.Value, start, request.StaffId, request.Profile, c);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async
            (long bookingId, ClaimsPrincipal principal, StudioBookings bookings, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c =>
                {
                    var user = await bookings.RequireUserAsync(principal.Identity?.Name);
                    return Results.Ok(await bookings.CancelAsync(user, StudioBooking.ClassKind, bookingId, c));
                }))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async
            (long bookingId, ClaimsPrincipal principal, StudioBookings bookings, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c =>
                {
                    var user = await bookings.RequireUserAsync(principal.Identity?.Name);
                    return Results.Ok(await bookings.CancelAsync(user, StudioBooking.AppointmentKind, bookingId, c));
                }))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioHttp.Admins, AuthenticationSchemes = StudioHttp.Scheme)] async
            (StudioQueries queries, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c => Results.Ok(await queries.ListTrainersAsync(c))))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioHttp.Admins, AuthenticationSchemes = StudioHttp.Scheme)] async
            (AdminClassBookingRequest request, StudioBookings bookings, MindbodyGateway gw, CancellationToken ct) =>
                await StudioHttp.RunAsync(gw, ct, async c =>
                {
                    if (string.IsNullOrWhiteSpace(request?.Shopper)) throw new StudioException(400, "'shopper' is required.");
                    if (request.ClassId is null) throw new StudioException(400, "'classId' is required.");
                    var shopper = await bookings.FindShopperAsync(request.Shopper);
                    var booking = await bookings.BookClassAsync(shopper, request.ClassId.Value, null, staff: true, c);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
