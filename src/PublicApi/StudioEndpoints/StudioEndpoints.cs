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

internal static class StudioAuth
{
    /// <summary>The caller's identity comes from the JWT (the only identity claim the issuer writes is the name).</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(401, "The token carries no user name.");
        return name;
    }
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, (DateOnly?, DateOnly?), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                await HandleAsync((from, to), studio, ct))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((DateOnly?, DateOnly?) range, StudioService studio) => HandleAsync(range, studio, default);

    public async Task<IResult> HandleAsync((DateOnly?, DateOnly?) range, StudioService studio, CancellationToken ct) =>
        Results.Ok(await studio.ListClassesAsync(range.Item1, range.Item2, ct));
}

/// <summary>Lists the times a session of a type can start.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, (int, DateOnly, DateOnly), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, DateOnly from, DateOnly to, StudioService studio, CancellationToken ct) =>
                await HandleAsync((sessionTypeId, from, to), studio, ct))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((int, DateOnly, DateOnly) request, StudioService studio) => HandleAsync(request, studio, default);

    public async Task<IResult> HandleAsync((int, DateOnly, DateOnly) request, StudioService studio, CancellationToken ct) =>
        Results.Ok(await studio.ListSlotsAsync(request.Item1, request.Item2, request.Item3, ct));
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, (string, ClassBookingRequestBody), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequestBody request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync((StudioAuth.UserName(user), request), studio, ct))
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((string, ClassBookingRequestBody) request, StudioService studio) => HandleAsync(request, studio, default);

    public async Task<IResult> HandleAsync((string, ClassBookingRequestBody) request, StudioService studio, CancellationToken ct)
    {
        var (booking, created) = await studio.BookClassAsync(request.Item1, request.Item2, ct);
        // A repeat of a booking already made answers with the same booking, as a success.
        return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, (string, AppointmentBookingRequestBody), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequestBody request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync((StudioAuth.UserName(user), request), studio, ct))
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((string, AppointmentBookingRequestBody) request, StudioService studio) => HandleAsync(request, studio, default);

    public async Task<IResult> HandleAsync((string, AppointmentBookingRequestBody) request, StudioService studio, CancellationToken ct)
    {
        var (booking, created) = await studio.BookAppointmentAsync(request.Item1, request.Item2, ct);
        return created ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint<IResult, (string, Guid), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Guid bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync((StudioAuth.UserName(user), bookingId), studio, ct))
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((string, Guid) request, StudioService studio) => HandleAsync(request, studio, default);

    public async Task<IResult> HandleAsync((string, Guid) request, StudioService studio, CancellationToken ct)
    {
        await studio.CancelClassBookingAsync(request.Item1, request.Item2, ct);
        return Results.NoContent();
    }
}

/// <summary>Cancels the signed-in shopper's own session booking.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint<IResult, (string, Guid), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Guid bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync((StudioAuth.UserName(user), bookingId), studio, ct))
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((string, Guid) request, StudioService studio) => HandleAsync(request, studio, default);

    public async Task<IResult> HandleAsync((string, Guid) request, StudioService studio, CancellationToken ct)
    {
        await studio.CancelAppointmentBookingAsync(request.Item1, request.Item2, ct);
        return Results.NoContent();
    }
}

/// <summary>Front desk: every trainer with their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) => Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioService studio) => Results.Ok(await studio.ListTrainersAsync(default));
}

/// <summary>Front desk: places a shopper in any class on the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, AdminClassBookingRequestBody, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequestBody request, StudioService studio, CancellationToken ct) =>
                await HandleAsync(request, studio, ct))
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(AdminClassBookingRequestBody request, StudioService studio) => HandleAsync(request, studio, default);

    public async Task<IResult> HandleAsync(AdminClassBookingRequestBody request, StudioService studio, CancellationToken ct)
    {
        var (booking, created) = await studio.BookClassForShopperAsync(request.Shopper ?? "", request.ClassId, ct);
        return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    }
}
