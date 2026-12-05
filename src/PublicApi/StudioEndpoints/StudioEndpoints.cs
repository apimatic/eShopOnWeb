using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ClassBookingRequest : FirstBookingDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : FirstBookingDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }

    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest : FirstBookingDetails
{
    public string? ShopperUserName { get; set; }
    public int? ClassId { get; set; }
}

internal static class StudioEndpointHelpers
{
    internal const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity: the user name the JWT carries.</summary>
    internal static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(401, "not_signed_in", "Sign in to use the studio.");
}

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (ClaimsPrincipal user, string? from, string? to, StudioQueryService studio, HttpContext http) =>
                Results.Ok(await studio.ListClassesAsync(StudioEndpointHelpers.UserName(user), from, to, http.RequestAborted)))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (int? sessionTypeId, string? from, string? to, StudioQueryService studio, HttpContext http) =>
                Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, http.RequestAborted)))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (ClaimsPrincipal user, ClassBookingRequest request, StudioBookingService bookings, HttpContext http) =>
                Results.Ok(await bookings.BookClassAsync(StudioEndpointHelpers.UserName(user), request.ClassId, request, false, http.RequestAborted)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (ClaimsPrincipal user, AppointmentBookingRequest request, StudioBookingService bookings, HttpContext http) =>
            {
                // the session's location is the natural home location when none is given on a first booking
                request.HomeLocationId ??= request.LocationId;
                return Results.Ok(await bookings.BookAppointmentAsync(StudioEndpointHelpers.UserName(user), request.SessionTypeId,
                    request.LocationId, request.StartTime, request.StaffId, request, http.RequestAborted));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels a shopper's own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (ClaimsPrincipal user, string bookingId, StudioBookingService bookings, HttpContext http) =>
                Results.Ok(await bookings.CancelAsync(StudioEndpointHelpers.UserName(user), StudioBooking.KindClass, bookingId, http.RequestAborted)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels a shopper's own one-to-one session.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (ClaimsPrincipal user, string bookingId, StudioBookingService bookings, HttpContext http) =>
                Results.Ok(await bookings.CancelAsync(StudioEndpointHelpers.UserName(user), StudioBooking.KindAppointment, bookingId, http.RequestAborted)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (StudioQueryService studio, HttpContext http) => Results.Ok(await studio.ListTrainersAsync(http.RequestAborted)))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointHelpers.Jwt)] async
            (AdminClassBookingRequest request, StudioBookingService bookings, Microsoft.AspNetCore.Identity.UserManager<ApplicationUser> users, HttpContext http) =>
            {
                if (string.IsNullOrWhiteSpace(request.ShopperUserName))
                {
                    throw new StudioException(400, "shopper_required", "shopperUserName is required.");
                }

                var shopper = await users.FindByNameAsync(request.ShopperUserName)
                    ?? throw new StudioException(404, "shopper_not_found", "There is no such shopper.");
                return Results.Ok(await bookings.BookClassAsync(shopper.UserName!, request.ClassId, request, true, http.RequestAborted));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
