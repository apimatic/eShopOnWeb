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

/// <summary>Shared helpers: the caller is always the identity in the JWT, never a value from the request.</summary>
internal static class StudioCaller
{
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "Sign in to use the studio.");

    /// <summary>201 for a new booking, 200 for a resent request that finds the booking already made.</summary>
    public static IResult Booking((BookingResponse Booking, bool Created) result) =>
        result.Created
            ? Results.Json(result.Booking, statusCode: StatusCodes.Status201Created)
            : Results.Ok(result.Booking);
}

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            async (string? from, string? to, StudioService studio, CancellationToken ct) =>
                await HandleAsync(from, to, studio, ct))
            .Produces<ListClassesResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(string? from, string? to, StudioService studio, CancellationToken ct) =>
        Results.Ok(await studio.ListClassesAsync(from, to, ct));
}

/// <summary>Lists the times a one-to-one session of a type can start, trainer free or not.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            async (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                await HandleAsync(sessionTypeId, from, to, studio, ct))
            .Produces<ListSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
        Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct));
}

/// <summary>Books a place in a class for the signed-in shopper.</summary>
public class StudioClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync(request, user, studio, ct))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
        StudioCaller.Booking(await studio.BookClassAsync(StudioCaller.UserName(user), request, ct));
}

/// <summary>Books a one-to-one session for the signed-in shopper.</summary>
public class StudioAppointmentBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync(request, user, studio, ct))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
        StudioCaller.Booking(await studio.BookAppointmentAsync(StudioCaller.UserName(user), request, ct));
}

/// <summary>Cancels one of the signed-in shopper's own class bookings.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync(bookingId, user, studio, ct))
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
        Results.Ok(await studio.CancelAsync(StudioCaller.UserName(user), StudioBookingKind.Class, bookingId, ct));
}

/// <summary>Cancels one of the signed-in shopper's own session bookings.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await HandleAsync(bookingId, user, studio, ct))
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
        Results.Ok(await studio.CancelAsync(StudioCaller.UserName(user), StudioBookingKind.Appointment, bookingId, ct));
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) => await HandleAsync(studio, ct))
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioService studio, CancellationToken ct) =>
        Results.Ok(await studio.ListTrainersAsync(ct));
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
                await HandleAsync(request, studio, ct))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
        StudioCaller.Booking(await studio.AdminBookClassAsync(request, ct));
}
