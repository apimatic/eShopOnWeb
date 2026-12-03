using System;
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

internal static class StudioIdentity
{
    /// <summary>The shopper is whoever the JWT says: its name claim. Nothing in the request can change that.</summary>
    public static string Username(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "Sign in to use studio bookings.");
}

internal static class StudioReplies
{
    public static IResult Booking(Guid correlationId, Once<StudioBookingDto> outcome) =>
        outcome.Pending
            ? Results.Accepted(null, new BookingResponse(correlationId) { Pending = true })
            : Results.Ok(new BookingResponse(correlationId) { Booking = outcome.Value });

    public static IResult Cancellation(Guid correlationId, Once<StudioCancelDto> outcome) =>
        outcome.Pending
            ? Results.Accepted(null, new CancelBookingResponse(correlationId) { Pending = true })
            : Results.Ok(new CancelBookingResponse(correlationId) { Cancellation = outcome.Value });
}

/// <summary>Lists the studio's classes a shopper can attend, for a range of days (default: today and the next 7).</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, ListClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new ListClassesRequest { From = from, To = to }, studio, ct);
            })
            .Produces<ListClassesResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListClassesRequest request, StudioService studio) =>
        HandleAsync(request, studio, CancellationToken.None);

    public async Task<IResult> HandleAsync(ListClassesRequest request, StudioService studio, CancellationToken ct)
    {
        var list = await studio.ListClassesAsync(request.From, request.To, ct);
        return Results.Ok(new ListClassesResponse(request.CorrelationId())
        {
            Classes = list.Classes,
            TotalResults = list.TotalResults,
            Truncated = list.Truncated,
        });
    }
}

/// <summary>Lists the times a session of one type can start on each day of a range, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, ListSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new ListSlotsRequest { SessionTypeId = sessionTypeId, From = from, To = to }, studio, ct);
            })
            .Produces<ListSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListSlotsRequest request, StudioService studio) =>
        HandleAsync(request, studio, CancellationToken.None);

    public async Task<IResult> HandleAsync(ListSlotsRequest request, StudioService studio, CancellationToken ct)
    {
        if (request.SessionTypeId is null) throw new StudioException(400, "sessionTypeId is required.");
        if (request.From is null || request.To is null) throw new StudioException(400, "from and to are required.");

        var list = await studio.ListSlotsAsync(request.SessionTypeId.Value, request.From.Value, request.To.Value, ct);
        return Results.Ok(new ListSlotsResponse(request.CorrelationId())
        {
            SessionTypeId = list.SessionTypeId,
            SessionTypeName = list.SessionTypeName,
            Slots = list.Slots,
        });
    }
}

/// <summary>Books a place in a class for the signed-in shopper.</summary>
public class StudioBookClassEndpoint : IEndpoint<IResult, ShopperRequest<BookClassRequest>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new ShopperRequest<BookClassRequest>(StudioIdentity.Username(user), body), studio, ct);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperRequest<BookClassRequest> request, StudioService studio) =>
        HandleAsync(request, studio, CancellationToken.None);

    public async Task<IResult> HandleAsync(ShopperRequest<BookClassRequest> request, StudioService studio, CancellationToken ct)
    {
        if (request.Body.ClassId <= 0) throw new StudioException(400, "classId is required.");
        var outcome = await studio.BookClassAsync(request.Username, request.Body.ClassId, request.Body, ct);
        return StudioReplies.Booking(request.CorrelationId(), outcome);
    }
}

/// <summary>Books a one-to-one session for the signed-in shopper.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, ShopperRequest<BookAppointmentRequest>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new ShopperRequest<BookAppointmentRequest>(StudioIdentity.Username(user), body), studio, ct);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ShopperRequest<BookAppointmentRequest> request, StudioService studio) =>
        HandleAsync(request, studio, CancellationToken.None);

    public async Task<IResult> HandleAsync(ShopperRequest<BookAppointmentRequest> request, StudioService studio, CancellationToken ct)
    {
        var body = request.Body;
        if (body.SessionTypeId <= 0) throw new StudioException(400, "sessionTypeId is required.");
        if (body.StartTime is null) throw new StudioException(400, "startTime is required.");
        var outcome = await studio.BookAppointmentAsync(request.Username, body.SessionTypeId, body.StartTime.Value, body.StaffId, body, ct);
        return StudioReplies.Booking(request.CorrelationId(), outcome);
    }
}

/// <summary>Cancels one of the signed-in shopper's own class bookings.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio) =>
            {
                return await HandleAsync(new CancelBookingRequest(StudioIdentity.Username(user), bookingId), studio);
            })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingRequest request, StudioService studio)
    {
        var outcome = await studio.CancelClassAsync(request.Username, request.BookingId, CancellationToken.None);
        return StudioReplies.Cancellation(request.CorrelationId(), outcome);
    }
}

/// <summary>Cancels one of the signed-in shopper's own one-to-one sessions.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio) =>
            {
                return await HandleAsync(new CancelBookingRequest(StudioIdentity.Username(user), bookingId), studio);
            })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingRequest request, StudioService studio)
    {
        var outcome = await studio.CancelAppointmentAsync(request.Username, request.BookingId, CancellationToken.None);
        return StudioReplies.Cancellation(request.CorrelationId(), outcome);
    }
}
