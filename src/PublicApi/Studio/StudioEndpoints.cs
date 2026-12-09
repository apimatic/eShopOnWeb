using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioHttp
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? throw new StudioException(401, "The token carries no user name.") : name;
    }

    public static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return StudioService.TryParseDate(value, out var d) ? d : throw new StudioException(400, $"'{name}' is not a valid date (yyyy-MM-dd).");
    }
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async (string? from, string? to, ClaimsPrincipal user,
                StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(StudioHttp.UserName(user), StudioHttp.ParseDate(from, "from"),
                    StudioHttp.ParseDate(to, "to"), ct)))
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async (int? sessionTypeId, string? from, string? to,
                StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListSlotsAsync(sessionTypeId, StudioHttp.ParseDate(from, "from"),
                    StudioHttp.ParseDate(to, "to"), ct)))
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async (ClassBookingRequest request, ClaimsPrincipal user,
                StudioService studio, CancellationToken ct) =>
                Results.Json(await studio.BookClassAsync(StudioHttp.UserName(user), request, ct), statusCode: StatusCodes.Status201Created))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async (long bookingId, ClaimsPrincipal user,
                StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelClassBookingAsync(StudioHttp.UserName(user), bookingId, ct)))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async (AppointmentBookingRequest request, ClaimsPrincipal user,
                StudioService studio, CancellationToken ct) =>
                Results.Json(await studio.BookAppointmentAsync(StudioHttp.UserName(user), request, ct), statusCode: StatusCodes.Status201Created))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Scheme)] async (long bookingId, ClaimsPrincipal user,
                StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelAppointmentBookingAsync(StudioHttp.UserName(user), bookingId, ct)))
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioHttp.Admins, AuthenticationSchemes = StudioHttp.Scheme)] async (StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListTrainersAsync(ct)))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioHttp.Admins, AuthenticationSchemes = StudioHttp.Scheme)] async (AdminClassBookingRequest request,
                StudioService studio, CancellationToken ct) =>
                Results.Json(await studio.AdminBookClassAsync(request, ct), statusCode: StatusCodes.Status201Created))
            .WithTags("StudioEndpoints");
    }
}
