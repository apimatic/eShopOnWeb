using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointHelpers
{
    /// <summary>The caller's eShop user name, taken from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new StudioException(System.Net.HttpStatusCode.Unauthorized, "The token carries no user name.");

    public static DateOnly? OptionalDate(string name, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!StudioService.TryParseDate(text, out var d))
            throw StudioException.BadRequest($"'{name}' must be a date in the form yyyy-MM-dd.");
        return d;
    }
}

public record StudioListClassesRequest(string? From, string? To, CancellationToken Ct);

/// <summary>Lists the classes a shopper can attend for a range of days.</summary>
public class StudioListClassesEndpoint : IEndpoint<IResult, StudioListClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioListClassesRequest(from, to, ct), studio))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListClassesRequest request, StudioService studio)
    {
        var from = StudioEndpointHelpers.OptionalDate("from", request.From);
        var to = StudioEndpointHelpers.OptionalDate("to", request.To);
        return Results.Ok(await studio.ListClassesAsync(from, to, request.Ct));
    }
}

public record StudioListSlotsRequest(int? SessionTypeId, string? From, string? To, CancellationToken Ct);

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioListSlotsEndpoint : IEndpoint<IResult, StudioListSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioListSlotsRequest(sessionTypeId, from, to, ct), studio))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListSlotsRequest request, StudioService studio)
    {
        if (request.SessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        var from = StudioEndpointHelpers.OptionalDate("from", request.From)
                   ?? throw StudioException.BadRequest("'from' is required.");
        var to = StudioEndpointHelpers.OptionalDate("to", request.To)
                 ?? throw StudioException.BadRequest("'to' is required.");
        return Results.Ok(await studio.ListSlotsAsync(request.SessionTypeId.Value, from, to, request.Ct));
    }
}

public record StudioBookClassRequest(string UserName, ClassBookingRequest Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioBookClassEndpoint : IEndpoint<IResult, StudioBookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ClassBookingRequest body, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioBookClassRequest(StudioEndpointHelpers.UserName(user), body, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioBookClassRequest request, StudioService studio)
    {
        if (request.Body.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
        return Results.Ok(await studio.BookClassAsync(request.UserName, request.Body, request.Ct));
    }
}

public record StudioBookAppointmentRequest(string UserName, AppointmentBookingRequest Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, StudioBookAppointmentRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, AppointmentBookingRequest body, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioBookAppointmentRequest(StudioEndpointHelpers.UserName(user), body, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioBookAppointmentRequest request, StudioService studio)
    {
        if (request.Body.SessionTypeId <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        return Results.Ok(await studio.BookAppointmentAsync(request.UserName, request.Body, request.Ct));
    }
}

public record StudioCancelRequest(string UserName, string BookingId, CancellationToken Ct);

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, string bookingId, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(StudioEndpointHelpers.UserName(user), bookingId, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService studio)
    {
        if (!Guid.TryParse(request.BookingId, out var id)) throw StudioException.NotFound("No such booking.");
        return Results.Ok(await studio.CancelAsync(request.UserName, id, StudioBooking.KindClass, request.Ct));
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, string bookingId, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(StudioEndpointHelpers.UserName(user), bookingId, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService studio)
    {
        if (!Guid.TryParse(request.BookingId, out var id)) throw StudioException.NotFound("No such booking.");
        return Results.Ok(await studio.CancelAsync(request.UserName, id, StudioBooking.KindAppointment, request.Ct));
    }
}

public record StudioListTrainersRequest(CancellationToken Ct);

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class StudioListTrainersEndpoint : IEndpoint<IResult, StudioListTrainersRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioListTrainersRequest(ct), studio))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListTrainersRequest request, StudioService studio) =>
        Results.Ok(await studio.ListTrainersAsync(request.Ct));
}

public record StudioAdminBookClassRequest(AdminClassBookingRequest Body, CancellationToken Ct);

/// <summary>A front-desk operator places a shopper in any class of the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, StudioAdminBookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest body, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioAdminBookClassRequest(body, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminBookClassRequest request, StudioService studio)
    {
        if (request.Body.ClassId <= 0) throw StudioException.BadRequest("'classId' is required.");
        return Results.Ok(await studio.AdminBookClassAsync(request.Body, request.Ct));
    }
}
