using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointSupport
{
    public const string Shoppers = JwtBearerDefaults.AuthenticationScheme;
    public const string Tag = "StudioEndpoints";

    /// <summary>The caller's identity is the user name in the JWT, never anything the caller sends.</summary>
    public static string Identity(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(System.Net.HttpStatusCode.Unauthorized, "The token carries no user name.");
}

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (string? from, string? to, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                return Results.Ok(await studio.ListClassesAsync(from, to, StudioEndpointSupport.Identity(user), budget.Token));
            })
            .Produces<StudioClassDto[]>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Lists the times a one-to-one session of a type can start.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                return Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, budget.Token));
            })
            .Produces<StudioSlotDto[]>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (BookClassRequest request, ClaimsPrincipal principal, StudioService studio, StudioClientService clients, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                var user = await clients.GetShopperAsync(StudioEndpointSupport.Identity(principal), false, budget.Token);
                var booking = await studio.BookClassAsync(user, request.ClassId, request, false, budget.Token);
                return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (BookAppointmentRequest request, ClaimsPrincipal principal, StudioService studio, StudioClientService clients, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                var user = await clients.GetShopperAsync(StudioEndpointSupport.Identity(principal), false, budget.Token);
                var booking = await studio.BookAppointmentAsync(user, request, budget.Token);
                return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                return Results.Ok(await studio.CancelClassAsync(StudioEndpointSupport.Identity(user), bookingId, budget.Token));
            })
            .Produces<StudioCancellationDto>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                return Results.Ok(await studio.CancelAppointmentAsync(StudioEndpointSupport.Identity(user), bookingId, budget.Token));
            })
            .Produces<StudioCancellationDto>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (StudioService studio, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                return Results.Ok(await studio.ListTrainersAsync(budget.Token));
            })
            .Produces<StudioTrainerDto[]>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointSupport.Shoppers)] async
            (AdminBookClassRequest request, StudioService studio, StudioClientService clients, HttpContext http) =>
            {
                using var budget = StudioService.Bound(http.RequestAborted);
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    throw StudioException.BadRequest("shopper is required.");
                var shopper = await clients.GetShopperAsync(request.Shopper.Trim(), true, budget.Token);
                var booking = await studio.BookClassAsync(shopper, request.ClassId, request, true, budget.Token);
                return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioEndpointSupport.Tag);
    }
}
