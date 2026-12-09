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

public record ClassBookingBody(int? ClassId, StudioClientDetails? Client);

public record AppointmentBookingBody(int? SessionTypeId, DateTimeOffset? StartTime, long? StaffId, StudioClientDetails? Client);

public record AdminClassBookingBody(string? Shopper, int? ClassId);

/// <summary>The identity of the caller comes only from the JWT.</summary>
internal static class StudioAuth
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;
    public static string? Name(ClaimsPrincipal user) => user.Identity?.Name;
}

/// <summary>Lists the studio's classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async (string? from, string? to, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.ListClassesAsync(from, to, ct)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session can start on each day, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async (ClassBookingBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.BookClassAsync(StudioAuth.Name(user), body?.ClassId, body?.Client, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async (AppointmentBookingBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.BookAppointmentAsync(StudioAuth.Name(user), body?.SessionTypeId, body?.StartTime, body?.StaffId, body?.Client, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.CancelClassBookingAsync(StudioAuth.Name(user), bookingId, ct)))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.CancelAppointmentBookingAsync(StudioAuth.Name(user), bookingId, ct)))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (StudioService studio, CancellationToken ct) => Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (AdminClassBookingBody body, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.BookClassForShopperAsync(body?.Shopper, body?.ClassId, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
