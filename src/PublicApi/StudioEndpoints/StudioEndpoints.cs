using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioResults
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs a handler; whatever the app cannot carry out becomes a 4xx with a reason.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioErrorDto(ex.Status, ex.Reason, ex.Message), statusCode: ex.Status);
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(499); // the caller went away
        }
    }

    public static IResult Booking((StudioBookingDto Booking, bool Created) result)
        => Results.Json(result.Booking, statusCode: result.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
}

/// <summary>Lists the classes shoppers can attend between two days (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioResults.Jwt)] (
                [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate,
                StudioCatalogService studio, CancellationToken ct) =>
                StudioResults.Run(async () => Results.Ok(await studio.ListClassesAsync(fromDate, toDate, ct))))
            .Produces<StudioClassDto[]>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start on each day between two dates.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioResults.Jwt)] (
                int? sessionTypeId, int? sessionType, [FromQuery(Name = "from")] DateOnly? fromDate,
                [FromQuery(Name = "to")] DateOnly? toDate, StudioCatalogService studio, CancellationToken ct) =>
                StudioResults.Run(async () =>
                {
                    var type = sessionTypeId ?? sessionType;
                    if (type is null) throw StudioException.BadRequest("session_type_required", "sessionTypeId is required.");
                    if (fromDate is null || toDate is null)
                        throw StudioException.BadRequest("range_required", "'from' and 'to' dates are required (yyyy-MM-dd).");
                    return Results.Ok(await studio.ListSlotsAsync(type.Value, fromDate.Value, toDate.Value, ct));
                }))
            .Produces<StudioSlotDto[]>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a place in a class for the signed-in shopper.</summary>
public class StudioClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioResults.Jwt)] (
                BookClassBody body, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
                StudioResults.Run(async () => StudioResults.Booking(
                    await studio.BookClassAsync(user.Identity?.Name, body.ClassId, body, admin: false, ct))))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a one-to-one session for the signed-in shopper.</summary>
public class StudioAppointmentBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioResults.Jwt)] (
                BookAppointmentBody body, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
                StudioResults.Run(async () => StudioResults.Booking(
                    await studio.BookAppointmentAsync(user.Identity?.Name, body.SessionTypeId, body.StartTime, body.LocationId, body, ct))))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioResults.Jwt)] (
                long bookingId, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
                StudioResults.Run(async () =>
                {
                    await studio.CancelClassBookingAsync(user.Identity?.Name, bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own session booking.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioResults.Jwt)] (
                long bookingId, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
                StudioResults.Run(async () =>
                {
                    await studio.CancelAppointmentBookingAsync(user.Identity?.Name, bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioResults.Admin, AuthenticationSchemes = StudioResults.Jwt)] (
                HttpContext http, StudioCatalogService studio, CancellationToken ct) =>
                StudioResults.Run(async () =>
                {
                    var trainers = await studio.ListTrainersAsync(ct);
                    http.Response.Headers.CacheControl = "no-store"; // personal contact details
                    return Results.Ok(trainers);
                }))
            .Produces<StudioTrainerDto[]>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioResults.Admin, AuthenticationSchemes = StudioResults.Jwt)] (
                AdminBookClassBody body, StudioBookingService studio, CancellationToken ct) =>
                StudioResults.Run(async () => StudioResults.Booking(
                    await studio.BookClassAsync(body.Shopper, body.ClassId, body, admin: true, ct))))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
