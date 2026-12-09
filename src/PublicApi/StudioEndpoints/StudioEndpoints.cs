using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared by the studio endpoints: identity from the JWT and one place that turns a refusal into a 4xx/5xx with a reason.</summary>
internal static class StudioHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string AdminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? UserName(HttpContext http) => http.User.Identity?.Name;

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (StudioException ex)
        {
            return Results.Json(new { reason = ex.Reason }, statusCode: ex.Status);
        }
    }

    public static IResult Unauthenticated() => Results.Json(new { reason = "The token carries no user name." }, statusCode: 401);
}

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] (string? from, string? to, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] (ClassBookingRequest request, HttpContext http, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () => StudioHttp.UserName(http) is { } user
                    ? Results.Ok(await studio.BookClassAsync(user, request, ct))
                    : StudioHttp.Unauthenticated()))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] (AppointmentBookingRequest request, HttpContext http, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () => StudioHttp.UserName(http) is { } user
                    ? Results.Ok(await studio.BookAppointmentAsync(user, request, ct))
                    : StudioHttp.Unauthenticated()))
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] (string bookingId, HttpContext http, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () =>
                {
                    if (StudioHttp.UserName(http) is not { } user) return StudioHttp.Unauthenticated();
                    await studio.CancelClassBookingAsync(user, bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] (string bookingId, HttpContext http, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () =>
                {
                    if (StudioHttp.UserName(http) is not { } user) return StudioHttp.Unauthenticated();
                    await studio.CancelAppointmentBookingAsync(user, bookingId, ct);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioHttp.AdminRole, AuthenticationSchemes = StudioHttp.Scheme)] (StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () => Results.Ok(await studio.ListTrainersAsync(ct))))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioHttp.AdminRole, AuthenticationSchemes = StudioHttp.Scheme)] (AdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(async () => Results.Ok(await studio.BookClassForShopperAsync(request, ct))))
            .WithTags("StudioEndpoints");
    }
}
