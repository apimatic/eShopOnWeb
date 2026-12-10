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
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT (the token carries the eShop user name as its Name claim).</summary>
    public static string? Caller(ClaimsPrincipal user)
        => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    public static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Json(await action());
        }
        catch (StudioException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }

    /// <summary>Reads a calendar date (2026-12-14, or a date-time whose date part is meant).</summary>
    public static bool TryDate(string? text, out DateOnly? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (DateOnly.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var d)) { value = d; return true; }
        if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dto))
        {
            value = DateOnly.FromDateTime(dto.DateTime);
            return true;
        }
        return false;
    }

    public static IResult Fail(int status, string message)
        => Results.Json(new { statusCode = status, message }, statusCode: status);
}

/// <summary>GET /api/studio/classes — the classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)]
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                if (!StudioHttp.TryDate(from, out var f)) return Task.FromResult(StudioHttp.Fail(400, "'from' must be a date such as 2026-12-14."));
                if (!StudioHttp.TryDate(to, out var t)) return Task.FromResult(StudioHttp.Fail(400, "'to' must be a date such as 2026-12-14."));
                return StudioHttp.Run(() => studio.ListClassesAsync(f, t, ct));
            })
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/slots — the times a session of a type can start on each day.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)]
            (string? sessionType, string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                if (!int.TryParse(sessionType, out var type) || type <= 0)
                    return Task.FromResult(StudioHttp.Fail(400, "sessionType is required and must be a session type id."));
                if (!StudioHttp.TryDate(from, out var f) || f is null || !StudioHttp.TryDate(to, out var t) || t is null)
                    return Task.FromResult(StudioHttp.Fail(400, "from and to are required dates such as 2026-12-14."));
                return StudioHttp.Run(() => studio.ListSlotsAsync(type, f.Value, t.Value, ct));
            })
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/class-bookings</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)]
            (StudioClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (caller is null) return Task.FromResult(StudioHttp.Fail(403, "The token carries no user name."));
                if (request.ClassId <= 0) return Task.FromResult(StudioHttp.Fail(400, "classId is required."));
                return StudioHttp.Run(() => studio.BookClassAsync(caller, request, ct));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/appointment-bookings</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)]
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (caller is null) return Task.FromResult(StudioHttp.Fail(403, "The token carries no user name."));
                if (request.SessionTypeId <= 0 || request.StartTime == default)
                    return Task.FromResult(StudioHttp.Fail(400, "sessionTypeId and startTime are required."));
                return StudioHttp.Run(() => studio.BookAppointmentAsync(caller, request, ct));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/class-bookings/{bookingId}</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)]
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (caller is null) return Task.FromResult(StudioHttp.Fail(403, "The token carries no user name."));
                return StudioHttp.Run(() => studio.CancelClassAsync(caller, bookingId, ct));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/appointment-bookings/{bookingId}</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)]
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var caller = StudioHttp.Caller(user);
                if (caller is null) return Task.FromResult(StudioHttp.Fail(403, "The token carries no user name."));
                return StudioHttp.Run(() => studio.CancelAppointmentAsync(caller, bookingId, ct));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/admin/trainers — administrators only.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioHttp.Admins, AuthenticationSchemes = StudioHttp.Jwt)]
            (bool? includeInactive, StudioService studio, CancellationToken ct) =>
                StudioHttp.Run(() => studio.ListTrainersAsync(includeInactive ?? false, ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/admin/class-bookings — administrators only.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioHttp.Admins, AuthenticationSchemes = StudioHttp.Jwt)]
            (StudioAdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
            {
                if (request.ClassId <= 0) return Task.FromResult(StudioHttp.Fail(400, "classId is required."));
                return StudioHttp.Run(() => studio.AdminBookClassAsync(request, ct));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
