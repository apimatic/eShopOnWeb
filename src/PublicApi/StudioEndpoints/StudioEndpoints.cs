using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Body of POST /api/studio/class-bookings.</summary>
public sealed class ClassBookingRequest : BookingDetails
{
    public int? ClassId { get; set; }
}

/// <summary>Body of POST /api/studio/appointment-bookings.</summary>
public sealed class AppointmentBookingRequest : BookingDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time; without an offset it is read in the studio's time zone.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
}

/// <summary>Body of POST /api/studio/admin/class-bookings.</summary>
public sealed class AdminClassBookingRequest : BookingDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static async Task<ShopperIdentity?> Identify(ClaimsPrincipal user, UserManager<ApplicationUser> users)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var account = await users.FindByNameAsync(name);
        return new ShopperIdentity(name, account?.Email);
    }

    public static IResult Unidentified() =>
        StudioResults.Error(401, "unauthenticated", "The token does not say who you are.");
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio,
                    ILogger<StudioClassesEndpoint> logger, string? from, string? to) =>
                    StudioResults.Run(logger, http, false, async ct => Results.Ok(await studio.ListClasses(from, to, ct))))
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio,
                    ILogger<StudioSlotsEndpoint> logger, int? sessionTypeId, string? from, string? to) =>
                    StudioResults.Run(logger, http, false, async ct => Results.Ok(await studio.ListSlots(sessionTypeId, from, to, ct))))
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio,
                    UserManager<ApplicationUser> users, ILogger<StudioClassBookingEndpoint> logger, ClassBookingRequest request) =>
                    StudioResults.Run(logger, http, true, async ct =>
                    {
                        var who = await StudioAuth.Identify(user, users);
                        if (who is null) return StudioAuth.Unidentified();
                        return Results.Ok(await studio.BookClass(who, request, request.ClassId, false, ct));
                    }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio,
                    UserManager<ApplicationUser> users, ILogger<StudioAppointmentBookingEndpoint> logger, AppointmentBookingRequest request) =>
                    StudioResults.Run(logger, http, true, async ct =>
                    {
                        var who = await StudioAuth.Identify(user, users);
                        if (who is null) return StudioAuth.Unidentified();
                        return Results.Ok(await studio.BookAppointment(who, request, request.SessionTypeId, request.StartTime, request.StaffId, ct));
                    }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio,
                    UserManager<ApplicationUser> users, ILogger<StudioCancelClassBookingEndpoint> logger, string bookingId) =>
                    StudioResults.Run(logger, http, true, async ct =>
                    {
                        if (!long.TryParse(bookingId, out var id) || id <= 0)
                            return StudioResults.Error(400, "invalid_booking_id", "'bookingId' must be a number.");
                        var who = await StudioAuth.Identify(user, users);
                        if (who is null) return StudioAuth.Unidentified();
                        return Results.Ok(await studio.CancelClass(who, id, ct));
                    }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio,
                    UserManager<ApplicationUser> users, ILogger<StudioCancelAppointmentBookingEndpoint> logger, string bookingId) =>
                    StudioResults.Run(logger, http, true, async ct =>
                    {
                        if (!long.TryParse(bookingId, out var id) || id <= 0)
                            return StudioResults.Error(400, "invalid_booking_id", "'bookingId' must be a number.");
                        var who = await StudioAuth.Identify(user, users);
                        if (who is null) return StudioAuth.Unidentified();
                        return Results.Ok(await studio.CancelAppointment(who, id, ct));
                    }))
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio,
                    ILogger<StudioTrainersEndpoint> logger) =>
                    StudioResults.Run(logger, http, false, async ct => Results.Ok(await studio.ListTrainers(ct))))
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] (HttpContext http, StudioService studio,
                    UserManager<ApplicationUser> users, ILogger<StudioAdminClassBookingEndpoint> logger, AdminClassBookingRequest request) =>
                    StudioResults.Run(logger, http, true, async ct =>
                    {
                        if (string.IsNullOrWhiteSpace(request.Shopper))
                            return StudioResults.Error(400, "shopper_required", "'shopper' (the shopper's user name) is required.");
                        var account = await users.FindByNameAsync(request.Shopper.Trim());
                        if (account is null)
                            return StudioResults.Error(404, "shopper_not_found", "There is no such shopper.");
                        var who = new ShopperIdentity(account.UserName!, account.Email);
                        return Results.Ok(await studio.BookClass(who, request, request.ClassId, true, ct));
                    }))
            .WithTags("StudioEndpoints");
    }
}
