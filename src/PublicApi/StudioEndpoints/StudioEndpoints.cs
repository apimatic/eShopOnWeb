using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class BookClassRequest : ClientProfile
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : ClientProfile
{
    public int? SessionTypeId { get; set; }
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminBookClassRequest
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's eShop identity, from the JWT.</summary>
    public static string User(HttpContext ctx) =>
        ctx.User.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } n ? n : throw new StudioException(401, "Sign in to use studio bookings.");
}

/// <summary>Studio classes, session times, bookings and staff, backed by Mindbody.</summary>
public class StudioEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (
                [FromQuery(Name = "from")] string? fromDate, [FromQuery(Name = "to")] string? toDate,
                HttpContext ctx, StudioService svc) =>
                Results.Ok(await svc.ListClassesAsync(fromDate, toDate, ctx.RequestAborted)))
            .Produces<ClassListResponse>().WithTags("StudioEndpoints");

        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (
                int? sessionTypeId, [FromQuery(Name = "from")] string? fromDate, [FromQuery(Name = "to")] string? toDate,
                HttpContext ctx, StudioService svc) =>
                Results.Ok(await svc.ListSlotsAsync(sessionTypeId, fromDate, toDate, ctx.RequestAborted)))
            .Produces<SlotListResponse>().WithTags("StudioEndpoints");

        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (BookClassRequest request, HttpContext ctx, StudioService svc) =>
                Results.Ok(await svc.BookClassAsync(StudioAuth.User(ctx), request.ClassId, request, ctx.RequestAborted)))
            .Produces<ClassBookingDto>().WithTags("StudioEndpoints");

        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (BookAppointmentRequest request, HttpContext ctx, StudioService svc) =>
                Results.Ok(await svc.BookAppointmentAsync(StudioAuth.User(ctx), request.SessionTypeId, request.StartTime,
                    request.StaffId, request.LocationId, request, ctx.RequestAborted)))
            .Produces<AppointmentBookingDto>().WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (long bookingId, HttpContext ctx, StudioService svc) =>
            {
                await svc.CancelClassBookingAsync(StudioAuth.User(ctx), bookingId, ctx.RequestAborted);
                return Results.NoContent();
            }).WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (long bookingId, HttpContext ctx, StudioService svc) =>
            {
                await svc.CancelAppointmentBookingAsync(StudioAuth.User(ctx), bookingId, ctx.RequestAborted);
                return Results.NoContent();
            }).WithTags("StudioEndpoints");

        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioAuth.Scheme)] async (
                HttpContext ctx, StudioService svc) => Results.Ok(await svc.ListTrainersAsync(ctx.RequestAborted)))
            .Produces<TrainerListResponse>().WithTags("StudioEndpoints");

        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioAuth.Scheme)] async (
                AdminBookClassRequest request, HttpContext ctx, StudioService svc) =>
                Results.Ok(await svc.BookClassForShopperAsync(request.Shopper ?? "", request.ClassId, ctx.RequestAborted)))
            .Produces<ClassBookingDto>().WithTags("StudioEndpoints");
    }
}
