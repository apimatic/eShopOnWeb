using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class BookClassRequest
{
    public int? ClassId { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public NewClientDetails? NewClient { get; set; }
}

public class BookAppointmentRequest
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, as listed by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public NewClientDetails? NewClient { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's user name (or email).</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

internal static class BookingResponses
{
    public static object Of(StudioBookingResult r) => new
    {
        bookingId = r.BookingId,
        kind = r.Kind,
        status = r.Status,
        name = r.Name,
        locationId = r.LocationId,
        startTime = r.StartTime,
        endTime = r.EndTime
    };
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, BookClassRequest request, StudioBookingService bookings) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    var classId = request.ClassId ?? throw new StudioException(400, "'classId' is required.");
                    var r = await bookings.BookClassAsync(StudioEndpointSupport.UserName(user), classId, request.NewClient, ct);
                    return Results.Ok(BookingResponses.Of(r));
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, BookAppointmentRequest request, StudioBookingService bookings) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    var type = request.SessionTypeId ?? throw new StudioException(400, "'sessionTypeId' is required.");
                    var location = request.LocationId ?? throw new StudioException(400, "'locationId' is required.");
                    var start = request.StartTime ?? throw new StudioException(400, "'startTime' is required (ISO-8601 with its UTC offset).");
                    var r = await bookings.BookAppointmentAsync(StudioEndpointSupport.UserName(user), type, location, start, request.StaffId, request.NewClient, ct);
                    return Results.Ok(BookingResponses.Of(r));
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, long bookingId, StudioBookingService bookings) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    var r = await bookings.CancelClassBookingAsync(StudioEndpointSupport.UserName(user), bookingId, ct);
                    return Results.Ok(new { bookingId = r.BookingId, kind = r.Kind, status = r.Status });
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClaimsPrincipal user, long bookingId, StudioBookingService bookings) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    var r = await bookings.CancelAppointmentBookingAsync(StudioEndpointSupport.UserName(user), bookingId, ct);
                    return Results.Ok(new { bookingId = r.BookingId, kind = r.Kind, status = r.Status });
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, AdminBookClassRequest request, StudioBookingService bookings) =>
                StudioEndpointSupport.RunAsync(http, async ct =>
                {
                    if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "'shopper' is required.");
                    var classId = request.ClassId ?? throw new StudioException(400, "'classId' is required.");
                    var r = await bookings.AdminBookClassAsync(request.Shopper.Trim(), classId, ct);
                    return Results.Ok(BookingResponses.Of(r));
                }))
            .WithTags("StudioEndpoints");
    }
}
