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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Shared handling for every studio endpoint: identity from the JWT, the time budget, and failures as 4xx/503 with a reason.</summary>
public static class StudioEndpointRunner
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;

    public static string? UserName(HttpContext ctx) =>
        ctx.User.FindFirstValue(ClaimTypes.Name) ?? ctx.User.Identity?.Name ?? ctx.User.FindFirstValue("unique_name");

    public static async Task<IResult> RunAsync(HttpContext ctx, Func<string, CancellationToken, Task<IResult>> work)
    {
        var user = UserName(ctx);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(StudioStore.Budget);   // the one total time budget of a request
        try
        {
            return await work(user, cts.Token);
        }
        catch (StudioException ex)
        {
            return Problem(ex.StatusCode, ex.Code, ex.Message);
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            return Problem(503, "upstream_timeout", "The studio service did not answer in time; try again.");
        }
    }

    private static IResult Problem(int status, string code, string reason) =>
        Results.Json(new { code, reason, status }, statusCode: status);
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointRunner.Shopper)] (HttpContext ctx, StudioCatalogService svc, DateOnly? from, DateOnly? to) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.ListClassesAsync(user, from, to, ct))))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointRunner.Shopper)] (HttpContext ctx, StudioCatalogService svc, int? sessionTypeId, int? sessionType, DateOnly? from, DateOnly? to) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.ListSlotsAsync(sessionTypeId ?? sessionType, from, to, ct))))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointRunner.Shopper)] (HttpContext ctx, StudioBookingService svc, ClassBookingRequest request) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.BookClassAsync(user, request, ct))))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointRunner.Shopper)] (HttpContext ctx, StudioBookingService svc, AppointmentBookingRequest request) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.BookAppointmentAsync(user, request, ct))))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointRunner.Shopper)] (HttpContext ctx, StudioBookingService svc, long bookingId) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.CancelClassAsync(user, bookingId, ct))))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointRunner.Shopper)] (HttpContext ctx, StudioBookingService svc, long bookingId) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.CancelAppointmentAsync(user, bookingId, ct))))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext ctx, StudioCatalogService svc) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.ListTrainersAsync(ct))))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext ctx, StudioBookingService svc, AdminClassBookingRequest request) =>
                StudioEndpointRunner.RunAsync(ctx, async (user, ct) => Results.Ok(await svc.AdminBookClassAsync(request, ct))))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
