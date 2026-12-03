using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioHttp
{
    public const string TAG = "StudioEndpoints";
    private const string SHOPPER_POLICY_SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs a studio call; when the app cannot carry out the request the answer is a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (StudioException ex)
        {
            return Results.Json(new ErrorResponse(ex.Status, ex.Reason), statusCode: ex.Status);
        }
    }

    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name ?? throw new StudioException(401, "The token carries no user name.");

    public static AuthorizeAttribute Shopper() => new() { AuthenticationSchemes = SHOPPER_POLICY_SCHEME };
}

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<ClassListResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Lists the times a session of a type can start, per day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .Produces<SlotListResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.BookClassAsync(StudioHttp.UserName(user), request, ct))))
            .Produces<BookingResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.BookAppointmentAsync(StudioHttp.UserName(user), request, ct))))
            .Produces<BookingResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Cancels one of the signed-in shopper's own class bookings.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.CancelBookingAsync(StudioHttp.UserName(user), bookingId, appointment: false, ct))))
            .Produces<BookingResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Cancels one of the signed-in shopper's own one-to-one bookings.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.CancelBookingAsync(StudioHttp.UserName(user), bookingId, appointment: true, ct))))
            .Produces<BookingResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<TrainerListResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
                await StudioHttp.Run(async () => Results.Ok(await studio.AdminBookClassAsync(request.Shopper, request.ClassId, ct))))
            .Produces<BookingResponse>()
            .WithTags(StudioHttp.TAG);
    }
}
