using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT (name claim).</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new StudioException(401, "unauthenticated", "The token carries no user name.");
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(from, to, ct)))
            .Produces<ClassListResponse>().WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session can start.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, string? from, string? to, int? pageSize, int? pageIndex, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, pageSize ?? 100, pageIndex ?? 0, ct)))
            .Produces<SlotListResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookClassAsync(StudioAuth.Caller(user), request, ct)))
            .Produces<BookingResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.BookAppointmentAsync(StudioAuth.Caller(user), request, ct)))
            .Produces<BookingResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelClassBookingAsync(StudioAuth.Caller(user), bookingId, ct)))
            .Produces<CancelResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelAppointmentAsync(StudioAuth.Caller(user), bookingId, ct)))
            .Produces<CancelResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? pageSize, int? pageIndex, bool? includeInactive, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListTrainersAsync(pageSize ?? 50, pageIndex ?? 0, includeInactive ?? false, ct)))
            .Produces<TrainerListResponse>().WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.AdminBookClassAsync(request.Shopper ?? string.Empty, request.ClassId, ct)))
            .Produces<BookingResponse>().WithTags("StudioEndpoints");
    }
}
