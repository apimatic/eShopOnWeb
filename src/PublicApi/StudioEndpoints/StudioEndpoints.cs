using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record ClassBookingRequest(int? ClassId, NewClientDetails? NewClient);

public record AppointmentBookingRequest(int? SessionTypeId, string? StartTime, int? LocationId, long? StaffId, NewClientDetails? NewClient);

public record AdminClassBookingRequest(string? Shopper, int? ClassId);

internal static class StudioAuth
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static IResult BadId() => Results.Json(new { status = 400, message = "bookingId must be a number." }, statusCode: 400);
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] (HttpContext http, StudioService studio, string? from, string? to) =>
                StudioEndpointRunner.RunAsync(http, async (identity, ct) => await studio.ListClassesAsync(identity, from, to, ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session can start, day by day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] (HttpContext http, StudioService studio, string? sessionTypeId, string? from, string? to) =>
                StudioEndpointRunner.RunAsync(http, async (_, ct) =>
                {
                    int? typeId = null;
                    if (!string.IsNullOrWhiteSpace(sessionTypeId))
                    {
                        if (!int.TryParse(sessionTypeId, out var parsed)) throw new StudioException(400, "'sessionTypeId' must be a number.");
                        typeId = parsed;
                    }
                    return await studio.ListSlotsAsync(typeId, from, to, ct);
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] (HttpContext http, StudioService studio, ClassBookingRequest request) =>
                StudioEndpointRunner.RunAsync(http, async (identity, ct) => await studio.BookClassAsync(identity, request?.ClassId, request?.NewClient, ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] (HttpContext http, StudioService studio, AppointmentBookingRequest request) =>
                StudioEndpointRunner.RunAsync(http, async (identity, ct) =>
                    await studio.BookAppointmentAsync(identity, request?.SessionTypeId, request?.StartTime, request?.LocationId, request?.StaffId, request?.NewClient, ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels one of the signed-in shopper's own class bookings.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (HttpContext http, StudioService studio, string bookingId) =>
                long.TryParse(bookingId, out var id)
                    ? await StudioEndpointRunner.RunAsync(http, async (identity, ct) => await studio.CancelClassBookingAsync(identity, id, ct))
                    : StudioAuth.BadId())
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels one of the signed-in shopper's own session bookings.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (HttpContext http, StudioService studio, string bookingId) =>
                long.TryParse(bookingId, out var id)
                    ? await StudioEndpointRunner.RunAsync(http, async (identity, ct) => await studio.CancelAppointmentBookingAsync(identity, id, ct))
                    : StudioAuth.BadId())
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] (HttpContext http, StudioService studio) =>
                StudioEndpointRunner.RunAsync(http, async (_, ct) => await studio.ListTrainersAsync(ct)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
                StudioEndpointRunner.RunAsync(http, async (_, ct) => await studio.BookClassForShopperAsync(request?.Shopper, request?.ClassId, ct)))
            .WithTags("StudioEndpoints");
    }
}
