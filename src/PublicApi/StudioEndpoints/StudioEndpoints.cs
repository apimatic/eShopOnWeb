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

/// <summary>
/// What every studio endpoint shares: the caller's identity from the JWT, one time budget for the whole
/// request, and one mapping from "the app cannot do this" to a 4xx/5xx with a reason.
/// </summary>
public static class StudioEndpointSupport
{
    /// <summary>The whole request, studio calls included, is answered within this time.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public const string TAG = "StudioEndpoints";

    public static string UserName(ClaimsPrincipal principal) =>
        principal.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token carries no user name.");

    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(Budget);
        try
        {
            return await action(budget.Token);
        }
        catch (StudioException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.StatusCode, title: Title(ex.StatusCode));
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(detail: "The studio did not answer in time. Please try again.", statusCode: 503, title: Title(503));
        }
    }

    private static string Title(int status) => status switch
    {
        400 => "Bad request",
        401 => "Unauthorized",
        404 => "Not found",
        409 => "Conflict",
        422 => "The studio cannot do that",
        >= 500 and < 600 => "The studio is unavailable",
        _ => "Request failed",
    };
}

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioEndpointSupport.RunAsync(http, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<StudioClassListResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio,
                int? sessionTypeId, int? sessionType, DateOnly? from, DateOnly? to) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                    Results.Ok(await studio.ListSlotsAsync(sessionTypeId ?? sessionType, from, to, ct))))
            .Produces<StudioSlotListResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}

public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, BookClassRequest request) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                    Results.Ok(await studio.BookClassAsync(StudioEndpointSupport.UserName(http.User), request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}

public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, BookAppointmentRequest request) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                    Results.Ok(await studio.BookAppointmentAsync(StudioEndpointSupport.UserName(http.User), request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, long bookingId) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                    Results.Ok(await studio.CancelClassBookingAsync(StudioEndpointSupport.UserName(http.User), bookingId, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}

public class StudioCancelAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, long bookingId) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                    Results.Ok(await studio.CancelAppointmentAsync(StudioEndpointSupport.UserName(http.User), bookingId, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio) =>
                StudioEndpointSupport.RunAsync(http, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<StudioTrainerListResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}

public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, AdminBookClassRequest request) =>
                StudioEndpointSupport.RunAsync(http, async ct => Results.Ok(await studio.AdminBookClassAsync(request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}
