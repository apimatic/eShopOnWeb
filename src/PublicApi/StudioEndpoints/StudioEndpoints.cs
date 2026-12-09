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

internal static class StudioEndpointSupport
{
    /// <summary>Total time one request may spend talking to the studio system (paging, token, SDK calls).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static string? UserName(HttpContext ctx) => ctx.User.Identity?.Name ?? ctx.User.FindFirstValue(ClaimTypes.Name);

    public static async Task<IResult> Run<T>(HttpContext ctx, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return Results.Json(await work(cts.Token));
        }
        catch (StudioException ex)
        {
            return Error(ex.Status, ex.Code, ex.Message);
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            return Error(504, "studio_timeout", "The studio system did not answer in time.");
        }
    }

    public static IResult Error(int status, string code, string message) =>
        Results.Json(new { statusCode = status, code, message }, statusCode: status);
}

/// <summary>Lists the studio's classes for a range of days.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio,
                    DateOnly? from, DateOnly? to) =>
                    StudioEndpointSupport.Run(ctx, ct => studio.ListClassesAsync(from, to, ct)))
            .Produces<StudioClassesResponse>().WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio,
                    int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                {
                    if (sessionTypeId is null || from is null || to is null)
                    {
                        return Task.FromResult(StudioEndpointSupport.Error(400, "invalid_request",
                            "sessionTypeId, from and to are required."));
                    }

                    return StudioEndpointSupport.Run(ctx, ct => studio.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct));
                })
            .Produces<StudioSlotsResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio,
                    ClassBookingRequest request) =>
                    StudioEndpointSupport.Run(ctx, ct => studio.BookClassAsync(StudioEndpointSupport.UserName(ctx), request, ct)))
            .Produces<StudioBookingResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio,
                    AppointmentBookingRequest request) =>
                    StudioEndpointSupport.Run(ctx, ct => studio.BookAppointmentAsync(StudioEndpointSupport.UserName(ctx), request, ct)))
            .Produces<StudioBookingResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio,
                    long bookingId) =>
                    StudioEndpointSupport.Run(ctx, ct => studio.CancelClassBookingAsync(StudioEndpointSupport.UserName(ctx), bookingId, ct)))
            .Produces<StudioCancelResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio,
                    long bookingId) =>
                    StudioEndpointSupport.Run(ctx, ct => studio.CancelAppointmentBookingAsync(StudioEndpointSupport.UserName(ctx), bookingId, ct)))
            .Produces<StudioCancelResponse>().WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio) =>
                    StudioEndpointSupport.Run(ctx, ct => studio.ListTrainersAsync(ct)))
            .Produces<StudioTrainersResponse>().WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk booking of a shopper into any class.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = StudioEndpointSupport.Scheme)] (HttpContext ctx, StudioService studio,
                    AdminClassBookingRequest request) =>
                    StudioEndpointSupport.Run(ctx, ct => studio.AdminBookClassAsync(request, ct)))
            .Produces<StudioBookingResponse>().WithTags("StudioEndpoints");
    }
}
