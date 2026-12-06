using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioHttp
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Shopper = Jwt;

    /// <summary>The caller's identity comes from the JWT (the only identity claim the token carries is the user name).</summary>
    public static string? UserName(ClaimsPrincipal user)
        => user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (StudioException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }

    public static IResult NoIdentity() => Results.Json(new { statusCode = 401, message = "Not signed in." }, statusCode: 401);

    public static IResult Invalid(string message) => Results.Json(new { statusCode = 400, message }, statusCode: 400);
}

// ---------------------------------------------------------------------------------------------- requests

public class ClassBookingBody : FirstBookingDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingBody : FirstBookingDetails
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingBody
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record ListClassesRequest(string? User, DateTime? From, DateTime? To, CancellationToken Ct);
public record ListSlotsRequest(int? SessionTypeId, DateTime? From, DateTime? To, CancellationToken Ct);
public record BookClassRequest(string? User, ClassBookingBody? Body, CancellationToken Ct);
public record BookAppointmentRequest(string? User, AppointmentBookingBody? Body, CancellationToken Ct);
public record CancelBookingRequest(string? User, long BookingId, CancellationToken Ct);
public record ListTrainersRequest(CancellationToken Ct);
public record AdminBookClassRequest(AdminClassBookingBody? Body, CancellationToken Ct);

// ---------------------------------------------------------------------------------------------- endpoints

/// <summary>Lists the classes a shopper can attend (default: today and the following 7 days).</summary>
public class ClassListEndpoint : IEndpoint<IResult, ListClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.Shopper)] async
            (ClaimsPrincipal user, DateTime? from, DateTime? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new ListClassesRequest(StudioHttp.UserName(user), from, to, ct), service))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListClassesRequest request, StudioService service) => StudioHttp.Run(async () =>
    {
        if (request.User is null) return StudioHttp.NoIdentity();
        return Results.Ok(await service.ListClassesAsync(request.User, request.From, request.To, request.Ct));
    });
}

/// <summary>Lists the times a one-to-one session can start on each day between two dates.</summary>
public class SlotListEndpoint : IEndpoint<IResult, ListSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.Shopper)] async
            (int? sessionTypeId, DateTime? from, DateTime? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new ListSlotsRequest(sessionTypeId, from, to, ct), service))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListSlotsRequest request, StudioService service) => StudioHttp.Run(async () =>
    {
        if (request.SessionTypeId is null) return StudioHttp.Invalid("'sessionTypeId' is required.");
        if (request.From is null || request.To is null) return StudioHttp.Invalid("'from' and 'to' are required.");
        return Results.Ok(await service.ListSlotsAsync(request.SessionTypeId.Value, request.From.Value, request.To.Value, request.Ct));
    });
}

/// <summary>A shopper books a place in a class.</summary>
public class ClassBookingCreateEndpoint : IEndpoint<IResult, BookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Shopper)] async
            (ClaimsPrincipal user, ClassBookingBody? body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new BookClassRequest(StudioHttp.UserName(user), body, ct), service))
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(BookClassRequest request, StudioService service) => StudioHttp.Run(async () =>
    {
        if (request.User is null) return StudioHttp.NoIdentity();
        if (request.Body?.ClassId is null) return StudioHttp.Invalid("'classId' is required.");
        var (booking, created) = await service.BookClassAsync(request.User, request.Body.ClassId.Value, request.Body, true, request.Ct);
        return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    });
}

/// <summary>A shopper books a one-to-one session.</summary>
public class AppointmentBookingCreateEndpoint : IEndpoint<IResult, BookAppointmentRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.Shopper)] async
            (ClaimsPrincipal user, AppointmentBookingBody? body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new BookAppointmentRequest(StudioHttp.UserName(user), body, ct), service))
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(BookAppointmentRequest request, StudioService service) => StudioHttp.Run(async () =>
    {
        if (request.User is null) return StudioHttp.NoIdentity();
        var body = request.Body;
        if (body?.SessionTypeId is null) return StudioHttp.Invalid("'sessionTypeId' is required.");
        if (body.StartTime is null) return StudioHttp.Invalid("'startTime' (ISO-8601 date-time with offset) is required.");
        var (booking, created) = await service.BookAppointmentAsync(request.User, body.SessionTypeId.Value, body.StartTime.Value, body.StaffId, body, request.Ct);
        return created ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    });
}

/// <summary>A shopper cancels their own class booking.</summary>
public class ClassBookingCancelEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Shopper)] async
            (ClaimsPrincipal user, long bookingId, StudioService service, CancellationToken ct) =>
                await HandleAsync(new CancelBookingRequest(StudioHttp.UserName(user), bookingId, ct), service))
            .Produces<CancelledBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(CancelBookingRequest request, StudioService service) => StudioHttp.Run(async () =>
    {
        if (request.User is null) return StudioHttp.NoIdentity();
        return Results.Ok(await service.CancelClassBookingAsync(request.User, request.BookingId, request.Ct));
    });
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class AppointmentBookingCancelEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.Shopper)] async
            (ClaimsPrincipal user, long bookingId, StudioService service, CancellationToken ct) =>
                await HandleAsync(new CancelBookingRequest(StudioHttp.UserName(user), bookingId, ct), service))
            .Produces<CancelledBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(CancelBookingRequest request, StudioService service) => StudioHttp.Run(async () =>
    {
        if (request.User is null) return StudioHttp.NoIdentity();
        return Results.Ok(await service.CancelAppointmentBookingAsync(request.User, request.BookingId, request.Ct));
    });
}

/// <summary>Front-desk: every trainer with all contact details.</summary>
public class TrainerListEndpoint : IEndpoint<IResult, ListTrainersRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService service, CancellationToken ct) =>
                await HandleAsync(new ListTrainersRequest(ct), service))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListTrainersRequest request, StudioService service) => StudioHttp.Run(async () =>
        Results.Ok(await service.ListTrainersAsync(request.Ct)));
}

/// <summary>Front-desk: places a shopper in any class in the timetable.</summary>
public class AdminClassBookingCreateEndpoint : IEndpoint<IResult, AdminBookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingBody? body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new AdminBookClassRequest(body, ct), service))
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(AdminBookClassRequest request, StudioService service) => StudioHttp.Run(async () =>
    {
        var body = request.Body;
        if (string.IsNullOrWhiteSpace(body?.Shopper)) return StudioHttp.Invalid("'shopper' is required.");
        if (body.ClassId is null) return StudioHttp.Invalid("'classId' is required.");
        var (booking, created) = await service.BookClassAsync(body.Shopper.Trim(), body.ClassId.Value, null, false, request.Ct);
        return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    });
}
