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

internal static class StudioAuth
{
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT (the token carries the user name as ClaimTypes.Name).</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name ?? throw new StudioException(401, "The token carries no user name.");
}

/// <summary>Everything an endpoint handler needs besides the service.</summary>
public record StudioCall(ClaimsPrincipal User, CancellationToken Ct);

public record ListClassesCall(StudioCall Call, string? From, string? To);

/// <summary>GET /api/studio/classes</summary>
public class StudioClassesEndpoint : IEndpoint<IResult, ListClassesCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, string? from, string? to, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new ListClassesCall(new StudioCall(user, ct), from, to), svc))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListClassesCall request, StudioService svc) =>
        Results.Ok(await svc.ListClassesAsync(request.From, request.To, request.Call.Ct));
}

public record ListSlotsCall(StudioCall Call, int? SessionTypeId, string? From, string? To);

/// <summary>GET /api/studio/slots</summary>
public class StudioSlotsEndpoint : IEndpoint<IResult, ListSlotsCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, int? sessionTypeId, string? from, string? to, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new ListSlotsCall(new StudioCall(user, ct), sessionTypeId, from, to), svc))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSlotsCall request, StudioService svc) =>
        Results.Ok(await svc.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Call.Ct));
}

public record BookClassCall(StudioCall Call, BookClassRequestBody Body);

/// <summary>POST /api/studio/class-bookings</summary>
public class StudioBookClassEndpoint : IEndpoint<IResult, BookClassCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, BookClassRequestBody body, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new BookClassCall(new StudioCall(user, ct), body), svc))
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookClassCall request, StudioService svc) =>
        Results.Ok(await svc.BookClassAsync(StudioAuth.UserName(request.Call.User), request.Body, request.Call.Ct));
}

public record BookAppointmentCall(StudioCall Call, BookAppointmentRequestBody Body);

/// <summary>POST /api/studio/appointment-bookings</summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, BookAppointmentCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, BookAppointmentRequestBody body, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new BookAppointmentCall(new StudioCall(user, ct), body), svc))
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookAppointmentCall request, StudioService svc) =>
        Results.Ok(await svc.BookAppointmentAsync(StudioAuth.UserName(request.Call.User), request.Body, request.Call.Ct));
}

public record CancelCall(StudioCall Call, long BookingId);

/// <summary>DELETE /api/studio/class-bookings/{bookingId}</summary>
public class StudioCancelClassEndpoint : IEndpoint<IResult, CancelCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, long bookingId, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new CancelCall(new StudioCall(user, ct), bookingId), svc))
            .Produces<CancelResult>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelCall request, StudioService svc) =>
        Results.Ok(await svc.CancelClassBookingAsync(StudioAuth.UserName(request.Call.User), request.BookingId, request.Call.Ct));
}

/// <summary>DELETE /api/studio/appointment-bookings/{bookingId}</summary>
public class StudioCancelAppointmentEndpoint : IEndpoint<IResult, CancelCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, long bookingId, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new CancelCall(new StudioCall(user, ct), bookingId), svc))
            .Produces<CancelResult>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelCall request, StudioService svc) =>
        Results.Ok(await svc.CancelAppointmentBookingAsync(StudioAuth.UserName(request.Call.User), request.BookingId, request.Call.Ct));
}

/// <summary>GET /api/studio/admin/trainers</summary>
public class StudioTrainersEndpoint : IEndpoint<IResult, StudioCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new StudioCall(user, ct), svc))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCall request, StudioService svc) =>
        Results.Ok(await svc.ListTrainersAsync(request.Ct));
}

public record AdminBookCall(StudioCall Call, AdminBookClassRequestBody Body);

/// <summary>POST /api/studio/admin/class-bookings</summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, AdminBookCall, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] async
            (ClaimsPrincipal user, AdminBookClassRequestBody body, StudioService svc, CancellationToken ct) =>
                await HandleAsync(new AdminBookCall(new StudioCall(user, ct), body), svc))
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminBookCall request, StudioService svc) =>
        Results.Ok(await svc.AdminBookClassAsync(request.Body, request.Call.Ct));
}
