using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

// Studio bookings (Mindbody). The caller's identity and role come from the JWT; provider failures surface as a
// 4xx/5xx with a reason through ExceptionMiddleware (StudioException).

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The eShop identity of the signed-in shopper, from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new StudioException(401, "Sign in to use studio bookings.");
}

/// <summary>Lists the studio's classes shoppers can attend</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (string? from, string? to,
                    StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.ListClassesAsync(from, to, ct)))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session can start on each day of a range</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (int? sessionTypeId, int? sessionType, string? from, string? to,
                    StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.ListSlotsAsync(sessionTypeId ?? sessionType, from, to, ct)))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (ClassBookingRequest request,
                    ClaimsPrincipal user, StudioService studio) =>
                    Results.Ok(await studio.BookClassAsync(StudioAuth.UserName(user), request)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (AppointmentBookingRequest request,
                    ClaimsPrincipal user, StudioService studio) =>
                    Results.Ok(await studio.BookAppointmentAsync(StudioAuth.UserName(user), request)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (long bookingId, ClaimsPrincipal user,
                    StudioService studio) =>
                    Results.Ok(await studio.CancelClassBookingAsync(StudioAuth.UserName(user), bookingId)))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async (long bookingId, ClaimsPrincipal user,
                    StudioService studio) =>
                    Results.Ok(await studio.CancelAppointmentBookingAsync(StudioAuth.UserName(user), bookingId)))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists every trainer with all contact details (administrators only)</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async (
                    StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Places a shopper in any class of the timetable (administrators only)</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async (
                    AdminClassBookingRequest request, StudioService studio) =>
                    Results.Ok(await studio.AdminBookClassAsync(request)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
