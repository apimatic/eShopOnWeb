using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT: its name claim.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    public static IResult Unidentified() =>
        Results.Json(new StudioError(401, "unauthenticated", "The token carries no user name."), statusCode: 401);
}

/// <summary>Lists the studio's classes that shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (string? from, string? to, HttpContext http,
                    StudioService studio, ILogger<StudioClassListEndpoint> logger) =>
                    StudioResults.Run(async () => Results.Ok(await studio.ListClasses(from, to, http.RequestAborted)), logger, http))
            .Produces<StudioClassListResponse>()
            .Produces<StudioError>(StatusCodes.Status400BadRequest)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (int? sessionTypeId, string? from, string? to,
                    HttpContext http, StudioService studio, ILogger<StudioSlotListEndpoint> logger) =>
                    StudioResults.Run(async () => Results.Ok(await studio.ListSlots(sessionTypeId, from, to, http.RequestAborted)), logger, http))
            .Produces<StudioSlotListResponse>()
            .Produces<StudioError>(StatusCodes.Status400BadRequest)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (ClassBookingRequest request, ClaimsPrincipal user,
                    HttpContext http, StudioService studio, ILogger<StudioClassBookingEndpoint> logger) =>
                    StudioResults.Run(async () =>
                        StudioAuth.UserName(user) is not { Length: > 0 } name
                            ? StudioAuth.Unidentified()
                            : Results.Ok(await studio.BookClass(name, request, http.RequestAborted)), logger, http))
            .Produces<ClassBookingResponse>()
            .Produces<StudioError>(StatusCodes.Status400BadRequest)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (AppointmentBookingRequest request, ClaimsPrincipal user,
                    HttpContext http, StudioService studio, ILogger<StudioAppointmentBookingEndpoint> logger) =>
                    StudioResults.Run(async () =>
                        StudioAuth.UserName(user) is not { Length: > 0 } name
                            ? StudioAuth.Unidentified()
                            : Results.Ok(await studio.BookAppointment(name, request, http.RequestAborted)), logger, http))
            .Produces<AppointmentBookingResponse>()
            .Produces<StudioError>(StatusCodes.Status400BadRequest)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (string bookingId, ClaimsPrincipal user,
                    HttpContext http, StudioService studio, ILogger<StudioClassBookingCancelEndpoint> logger) =>
                    StudioResults.Run(async () =>
                    {
                        if (StudioAuth.UserName(user) is not { Length: > 0 } name)
                        {
                            return StudioAuth.Unidentified();
                        }

                        await studio.CancelClassBooking(name, bookingId, http.RequestAborted);
                        return Results.NoContent();
                    }, logger, http))
            .Produces(StatusCodes.Status204NoContent)
            .Produces<StudioError>(StatusCodes.Status404NotFound)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (string bookingId, ClaimsPrincipal user,
                    HttpContext http, StudioService studio, ILogger<StudioAppointmentBookingCancelEndpoint> logger) =>
                    StudioResults.Run(async () =>
                    {
                        if (StudioAuth.UserName(user) is not { Length: > 0 } name)
                        {
                            return StudioAuth.Unidentified();
                        }

                        await studio.CancelAppointmentBooking(name, bookingId, http.RequestAborted);
                        return Results.NoContent();
                    }, logger, http))
            .Produces(StatusCodes.Status204NoContent)
            .Produces<StudioError>(StatusCodes.Status404NotFound)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http,
                    StudioService studio, ILogger<StudioTrainerListEndpoint> logger) =>
                    StudioResults.Run(async () => Results.Ok(await studio.ListTrainers(http.RequestAborted)), logger, http))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] (AdminClassBookingRequest request,
                    HttpContext http, StudioService studio, UserManager<ApplicationUser> users,
                    ILogger<StudioAdminClassBookingEndpoint> logger) =>
                    StudioResults.Run(async () =>
                    {
                        if (string.IsNullOrWhiteSpace(request.Shopper))
                        {
                            throw StudioException.BadRequest("shopper_required", "'shopper' is required.");
                        }

                        var shopper = await users.FindByNameAsync(request.Shopper.Trim())
                                      ?? await users.FindByEmailAsync(request.Shopper.Trim())
                                      ?? throw StudioException.NotFound("shopper_not_found", "There is no such shopper.");
                        var name = shopper.UserName ?? request.Shopper.Trim();
                        return Results.Ok(await studio.AdminBookClass(name, shopper.Email, request, http.RequestAborted));
                    }, logger, http))
            .Produces<ClassBookingResponse>()
            .Produces<StudioError>(StatusCodes.Status400BadRequest)
            .WithTags("StudioEndpoints");
    }
}
