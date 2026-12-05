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

/// <summary>The new-client details, flat on the booking request (only read on a shopper's first booking).</summary>
public class StudioClientFields
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    public StudioClientDetails ToDetails() => new()
    {
        HomeLocationId = HomeLocationId, FirstName = FirstName, LastName = LastName, StreetAddress = StreetAddress,
        City = City, State = State, PostalCode = PostalCode, MobilePhone = MobilePhone, ReferredBy = ReferredBy,
        BirthDate = BirthDate is { } b ? DateOnly.FromDateTime(b) : null,
    };
}

public class ClassBookingRequest : StudioClientFields
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientFields
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest : StudioClientFields
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

internal static class StudioHttp
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public static string? Caller(ClaimsPrincipal user) => user.Identity?.Name;

    public static IResult Booked(StudioBookingResult r) => r.Status switch
    {
        "pending" => Results.Json(r, statusCode: StatusCodes.Status202Accepted),
        _ when r.Created => Results.Json(r, statusCode: StatusCodes.Status201Created),
        _ => Results.Ok(r),
    };

    public static T Need<T>(T? value, string name) where T : struct =>
        value ?? throw new StudioException(StatusCodes.Status400BadRequest, $"{name} is required.");
}

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)] async (DateOnly? from, DateOnly? to, StudioCatalogService catalog, CancellationToken ct) =>
                Results.Ok(await catalog.ListClassesAsync(from, to, ct)))
            .Produces<StudioClassListResponse>().WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)] async (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioCatalogService catalog, CancellationToken ct) =>
                Results.Ok(await catalog.ListSlotsAsync(
                    StudioHttp.Need(sessionTypeId, "sessionTypeId"), StudioHttp.Need(from, "from"), StudioHttp.Need(to, "to"), ct)))
            .Produces<StudioSlotListResponse>().WithTags("StudioEndpoints");
    }
}

/// <summary>Books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)] async (ClassBookingRequest request, ClaimsPrincipal caller, StudioBookingService bookings, CancellationToken ct) =>
            {
                var classId = StudioHttp.Need(request.ClassId, "classId");
                var user = await bookings.FindUserAsync(StudioHttp.Caller(caller));
                return StudioHttp.Booked(await bookings.BookClassAsync(user, classId, request.ToDetails(), byStaff: false, ct));
            })
            .Produces<StudioBookingResult>().WithTags("StudioEndpoints");
    }
}

/// <summary>Books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)] async (AppointmentBookingRequest request, ClaimsPrincipal caller, StudioBookingService bookings, CancellationToken ct) =>
            {
                var sessionTypeId = StudioHttp.Need(request.SessionTypeId, "sessionTypeId");
                var locationId = StudioHttp.Need(request.LocationId, "locationId");
                var start = StudioHttp.Need(request.StartTime, "startTime");
                var user = await bookings.FindUserAsync(StudioHttp.Caller(caller));
                return StudioHttp.Booked(await bookings.BookAppointmentAsync(user, sessionTypeId, locationId, start, request.StaffId, request.ToDetails(), ct));
            })
            .Produces<StudioBookingResult>().WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)] async (long bookingId, ClaimsPrincipal caller, StudioBookingService bookings, CancellationToken ct) =>
            {
                var user = await bookings.FindUserAsync(StudioHttp.Caller(caller));
                return Results.Ok(await bookings.CancelClassAsync(user, bookingId, ct));
            })
            .Produces<StudioBookingResult>().WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioHttp.Jwt)] async (long bookingId, ClaimsPrincipal caller, StudioBookingService bookings, CancellationToken ct) =>
            {
                var user = await bookings.FindUserAsync(StudioHttp.Caller(caller));
                return Results.Ok(await bookings.CancelAppointmentAsync(user, bookingId, ct));
            })
            .Produces<StudioBookingResult>().WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioHttp.Jwt)] async (StudioCatalogService catalog, CancellationToken ct) =>
                Results.Ok(await catalog.ListTrainersAsync(ct)))
            .Produces<StudioTrainerListResponse>().WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioHttp.Jwt)] async (AdminClassBookingRequest request, StudioBookingService bookings, CancellationToken ct) =>
            {
                var classId = StudioHttp.Need(request.ClassId, "classId");
                var shopper = await bookings.FindUserAsync(request.Shopper, shopperNamedByStaff: true);
                return StudioHttp.Booked(await bookings.BookClassAsync(shopper, classId, request.ToDetails(), byStaff: true, ct));
            })
            .Produces<StudioBookingResult>().WithTags("StudioEndpoints");
    }
}
