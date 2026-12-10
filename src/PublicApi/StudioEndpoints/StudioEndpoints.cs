using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioCaller
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's eShop user name, taken from the JWT (never from the request).</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value;

    public static string RequireUserName(ClaimsPrincipal user) =>
        UserName(user) ?? throw new StudioException(401, "The token does not identify a user.");
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioCaller.Scheme)] async
            (string? from, string? to, ClaimsPrincipal user, StudioReads reads, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.Budget(ct);
                return Results.Ok(await reads.ListClassesAsync(StudioCaller.UserName(user), from, to, budget.Token));
            })
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioCaller.Scheme)] async
            (int? sessionTypeId, string? from, string? to, StudioReads reads, CancellationToken ct) =>
            {
                if (sessionTypeId is null)
                {
                    throw StudioException.BadRequest("'sessionTypeId' is required.");
                }

                using var budget = MindbodyGateway.Budget(ct);
                return Results.Ok(await reads.ListSlotsAsync(sessionTypeId.Value, from, to, budget.Token));
            })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioCaller.Scheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
            {
                var userName = StudioCaller.RequireUserName(user);
                if (request.ClassId <= 0)
                {
                    throw StudioException.BadRequest("'classId' is required.");
                }

                using var budget = MindbodyGateway.Budget(ct);
                var booking = await bookings.BookClassAsync(userName, request.ClassId, request.Client, byFrontDesk: false, budget.Token);
                return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioCaller.Scheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
            {
                var userName = StudioCaller.RequireUserName(user);
                if (request.SessionTypeId <= 0)
                {
                    throw StudioException.BadRequest("'sessionTypeId' is required.");
                }

                using var budget = MindbodyGateway.Budget(ct);
                var booking = await bookings.BookAppointmentAsync(userName, request, budget.Token);
                return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioCaller.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
            {
                var userName = StudioCaller.RequireUserName(user);
                using var budget = MindbodyGateway.Budget(ct);
                await bookings.CancelClassAsync(userName, bookingId, budget.Token);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioCaller.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
            {
                var userName = StudioCaller.RequireUserName(user);
                using var budget = MindbodyGateway.Budget(ct);
                await bookings.CancelAppointmentAsync(userName, bookingId, budget.Token);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioCaller.Admins, AuthenticationSchemes = StudioCaller.Scheme)] async
            (StudioReads reads, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.Budget(ct);
                return Results.Ok(await reads.ListTrainersAsync(budget.Token));
            })
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioCaller.Admins, AuthenticationSchemes = StudioCaller.Scheme)] async
            (AdminClassBookingRequest request, Microsoft.AspNetCore.Identity.UserManager<Microsoft.eShopWeb.Infrastructure.Identity.ApplicationUser> users,
             StudioBookings bookings, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                {
                    throw StudioException.BadRequest("'shopper' is required.");
                }

                if (request.ClassId <= 0)
                {
                    throw StudioException.BadRequest("'classId' is required.");
                }

                var shopper = await users.FindByNameAsync(request.Shopper)
                    ?? throw StudioException.NotFound("There is no such shopper.");
                using var budget = MindbodyGateway.Budget(ct);
                var booking = await bookings.BookClassAsync(shopper.UserName!, request.ClassId, request.Client, byFrontDesk: true, budget.Token);
                return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
