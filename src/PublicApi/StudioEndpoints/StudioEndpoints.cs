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

    /// <summary>Runs one studio request inside its total budget and answers a failure as a 4xx/5xx with its reason.</summary>
    public static async Task<IResult> RunAsync(HttpContext http, StudioService svc, Func<CancellationToken, Task<IResult>> work)
    {
        try
        {
            return await svc.BudgetedAsync(http.RequestAborted, work);
        }
        catch (StudioException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.StatusCode, title: ReasonPhrase(ex.StatusCode));
        }
    }

    public static IResult Replay((int Status, string Json) result) =>
        Results.Content(result.Json, "application/json", System.Text.Encoding.UTF8, result.Status);

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    private static string ReasonPhrase(int status) => status switch
    {
        400 => "Bad request",
        404 => "Not found",
        409 => "Conflict",
        422 => "The studio refused the request",
        502 => "Studio system error",
        503 => "Studio system unavailable",
        504 => "Studio system timeout",
        _ => "Request failed",
    };
}

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (DateOnly? from, DateOnly? to, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct => Results.Ok(await svc.ListClassesAsync(from, to, ct))))
            .Produces<StudioClassListResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Lists the times a one-to-one session can start, independent of trainer availability.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int? sessionTypeId, DateOnly? from, DateOnly? to, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct =>
                {
                    if (sessionTypeId == null || from == null || to == null)
                        throw StudioException.BadRequest("sessionTypeId, from and to are required.");
                    return Results.Ok(await svc.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct));
                }))
            .Produces<StudioSlotListResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClassBookingRequest request, ClaimsPrincipal user, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct =>
                {
                    var name = StudioHttp.UserName(user) ?? throw StudioException.BadRequest("The token carries no user name.");
                    return StudioHttp.Replay(await svc.BookClassAsync(name, request, byStaff: false, ct));
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (AppointmentBookingRequest request, ClaimsPrincipal user, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct =>
                {
                    var name = StudioHttp.UserName(user) ?? throw StudioException.BadRequest("The token carries no user name.");
                    return StudioHttp.Replay(await svc.BookAppointmentAsync(name, request, ct));
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string bookingId, ClaimsPrincipal user, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct =>
                {
                    var name = StudioHttp.UserName(user) ?? throw StudioException.BadRequest("The token carries no user name.");
                    return StudioHttp.Replay(await svc.CancelClassAsync(name, bookingId, ct));
                }))
            .Produces<StudioCancelDto>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string bookingId, ClaimsPrincipal user, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct =>
                {
                    var name = StudioHttp.UserName(user) ?? throw StudioException.BadRequest("The token carries no user name.");
                    return StudioHttp.Replay(await svc.CancelAppointmentAsync(name, bookingId, ct));
                }))
            .Produces<StudioCancelDto>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (bool? includeInactive, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct => Results.Ok(await svc.ListTrainersAsync(includeInactive ?? false, ct))))
            .Produces<StudioTrainerListResponse>()
            .WithTags(StudioHttp.TAG);
    }
}

/// <summary>A front-desk operator places a shopper in a class.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (AdminClassBookingRequest request, HttpContext http, StudioService svc) =>
                StudioHttp.RunAsync(http, svc, async ct =>
                {
                    if (string.IsNullOrWhiteSpace(request.ShopperUserName)) throw StudioException.BadRequest("shopperUserName is required.");
                    return StudioHttp.Replay(await svc.BookClassAsync(request.ShopperUserName.Trim(),
                        new ClassBookingRequest { ClassId = request.ClassId }, byStaff: true, ct));
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioHttp.TAG);
    }
}
