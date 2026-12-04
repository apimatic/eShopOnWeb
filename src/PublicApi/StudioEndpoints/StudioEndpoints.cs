using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio's classes a shopper can attend</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                string? from, string? to) =>
                StudioResults.RunAsync(http, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start, day by day</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                string? sessionTypeId, string? from, string? to) =>
                StudioResults.RunAsync(http, async ct =>
                {
                    if (!int.TryParse(sessionTypeId, out var id))
                        return StudioResults.Problem(400, "sessionTypeId is required and must be a number.");
                    return Results.Ok(await studio.ListSlotsAsync(id, from, to, ct));
                }))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user,
                StudioService studio) =>
                StudioResults.RunAsync(http, async ct =>
                {
                    var name = StudioResults.UserName(user);
                    if (name is null) return StudioResults.Unauthorized();
                    var request = await StudioResults.ReadBodyAsync<ClassBookingRequest>(http.Request, ct);
                    if (request is null || request.ClassId <= 0) return StudioResults.Problem(400, "classId is required.");
                    return Results.Ok(await studio.BookClassAsync(name, request, ct));
                }))
            .Produces<ClassBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user,
                StudioService studio) =>
                StudioResults.RunAsync(http, async ct =>
                {
                    var name = StudioResults.UserName(user);
                    if (name is null) return StudioResults.Unauthorized();
                    var request = await StudioResults.ReadBodyAsync<AppointmentBookingRequest>(http.Request, ct);
                    if (request is null || request.SessionTypeId <= 0 || request.LocationId <= 0)
                        return StudioResults.Problem(400, "sessionTypeId, locationId and startTime are required.");
                    return Results.Ok(await studio.BookAppointmentAsync(name, request, ct));
                }))
            .Produces<AppointmentBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user,
                StudioService studio, string bookingId) =>
                StudioResults.RunAsync(http, async ct =>
                {
                    var name = StudioResults.UserName(user);
                    if (name is null) return StudioResults.Unauthorized();
                    if (!long.TryParse(bookingId, out var id)) return StudioResults.Problem(404, "There is no such booking.");
                    return Results.Ok(await studio.CancelClassBookingAsync(name, id, ct));
                }))
            .Produces<CancelResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user,
                StudioService studio, string bookingId) =>
                StudioResults.RunAsync(http, async ct =>
                {
                    var name = StudioResults.UserName(user);
                    if (name is null) return StudioResults.Unauthorized();
                    if (!long.TryParse(bookingId, out var id)) return StudioResults.Problem(404, "There is no such booking.");
                    return Results.Ok(await studio.CancelAppointmentBookingAsync(name, id, ct));
                }))
            .Produces<CancelResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioResults.RunAsync(http, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class on the timetable</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioResults.RunAsync(http, async ct =>
                {
                    var request = await StudioResults.ReadBodyAsync<AdminClassBookingRequest>(http.Request, ct);
                    if (request is null || request.ClassId <= 0) return StudioResults.Problem(400, "shopper and classId are required.");
                    return Results.Ok(await studio.AdminBookClassAsync(request, ct));
                }))
            .Produces<ClassBookingResult>()
            .WithTags("StudioEndpoints");
    }
}
