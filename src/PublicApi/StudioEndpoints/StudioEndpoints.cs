using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioCaller
{
    /// <summary>The caller's eShop user name, from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token carries no user name.", "unauthenticated");

    public static IResult Booking(StudioBookingDto dto) =>
        dto.Created ? Results.Created($"api/studio/bookings/{dto.BookingId}", dto) : Results.Ok(dto);
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.RunAsync(token => studio.ListClassesAsync(from, to, token), ct)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start, per day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.RunAsync(token => studio.ListSlotsAsync(sessionTypeId, from, to, token), ct)))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a place in a class for the signed-in shopper.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var userName = StudioCaller.UserName(user);
                return StudioCaller.Booking(await studio.RunAsync(
                    token => studio.BookClassAsync(userName, request.ClassId, request.Registration, admin: false, token), ct));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a one-to-one session for the signed-in shopper.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var userName = StudioCaller.UserName(user);
                return StudioCaller.Booking(await studio.RunAsync(token => studio.BookAppointmentAsync(userName, request, token), ct));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var userName = StudioCaller.UserName(user);
                return Results.Ok(await studio.RunAsync(
                    token => studio.CancelBookingAsync(userName, StudioBookingClaim.ClassKind, bookingId, token), ct));
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one booking.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var userName = StudioCaller.UserName(user);
                return Results.Ok(await studio.RunAsync(
                    token => studio.CancelBookingAsync(userName, StudioBookingClaim.AppointmentKind, bookingId, token), ct));
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (bool? includeInactive, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.RunAsync(token => studio.ListTrainersAsync(includeInactive == true, token), ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                {
                    throw new StudioException(400, "'shopper' is required.", "invalid_request");
                }

                return StudioCaller.Booking(await studio.RunAsync(
                    token => studio.BookClassAsync(request.Shopper, request.ClassId, request.Registration, admin: true, token), ct));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
