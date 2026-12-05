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

internal static class StudioRoutes
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;

    public static string UserOf(ClaimsPrincipal principal) =>
        principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name
        ?? throw new StudioException(401, "The token carries no user.");

    /// <summary>Turns a studio refusal into a 4xx/5xx answer with its reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (StudioException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }
}

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioRoutes.Shopper)] (DateTime? from, DateTime? to, StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.ListClassesAsync(from, to, ct)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioRoutes.Shopper)] (int? sessionTypeId, DateTime? from, DateTime? to, StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioRoutes.Shopper)] (ClassBookingRequestBody body, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.BookClassAsync(StudioRoutes.UserOf(principal), body, ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioRoutes.Shopper)] (AppointmentBookingRequestBody body, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.BookAppointmentAsync(StudioRoutes.UserOf(principal), body, ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioRoutes.Shopper)] (long bookingId, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.CancelClassAsync(StudioRoutes.UserOf(principal), bookingId, ct)))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioRoutes.Shopper)] (long bookingId, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.CancelAppointmentAsync(StudioRoutes.UserOf(principal), bookingId, ct)))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.ListTrainersAsync(ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (AdminClassBookingRequestBody body, StudioService studio, CancellationToken ct) =>
                StudioRoutes.Run(() => studio.AdminBookClassAsync(body, ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
