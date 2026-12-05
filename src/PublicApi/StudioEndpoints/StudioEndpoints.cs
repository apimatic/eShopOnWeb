using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller identity comes from the JWT only.</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? throw new StudioException(401, "Not signed in.");
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, StudioClassListEndpoint.Query, StudioService>
{
    public record Query(DateOnly? From, DateOnly? To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async
            (DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new Query(from, to, ct), service))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Query request, StudioService service) =>
        Results.Ok(await service.ListClassesAsync(request.From, request.To, request.Ct));
}

/// <summary>Lists the times a session can start on each day between two dates.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, StudioSlotListEndpoint.Query, StudioService>
{
    public record Query(int SessionTypeId, DateOnly? From, DateOnly? To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async
            (int sessionTypeId, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new Query(sessionTypeId, from, to, ct), service))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Query request, StudioService service) =>
        Results.Ok(await service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
}

public class StudioClassBookingRequest : StudioNewClientRequest
{
    public int ClassId { get; set; }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, StudioClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async
            (StudioClassBookingRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                request.Username = StudioAuth.Caller(user);
                return await Handle(request, service, ct);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioClassBookingRequest request, StudioService service) =>
        Handle(request, service, CancellationToken.None);

    private static async Task<IResult> Handle(StudioClassBookingRequest request, StudioService service, CancellationToken ct)
    {
        if (request.ClassId <= 0) throw new StudioException(400, "classId is required.");
        return Results.Ok(await service.BookClassAsync(request.Username, request.ClassId, request, byStaff: false, ct));
    }
}

public class StudioAppointmentBookingRequest : StudioNewClientRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset; one of the times from the slots list.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, StudioAppointmentBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                request.Username = StudioAuth.Caller(user);
                return await Handle(request, service, ct);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioAppointmentBookingRequest request, StudioService service) =>
        Handle(request, service, CancellationToken.None);

    private static async Task<IResult> Handle(StudioAppointmentBookingRequest request, StudioService service, CancellationToken ct)
    {
        if (request.SessionTypeId <= 0) throw new StudioException(400, "sessionTypeId is required.");
        if (request.StartTime == null) throw new StudioException(400, "startTime is required.");
        return Results.Ok(await service.BookAppointmentAsync(request.Username, request.SessionTypeId, request.StartTime.Value,
            request.StaffId, request.LocationId, request, ct));
    }
}

public record StudioCancelRequest(Guid BookingId, string Username, CancellationToken Ct);

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async
            (Guid bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(bookingId, StudioAuth.Caller(user), ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService service) =>
        Results.Ok(await service.CancelAsync(request.Username, request.BookingId, StudioBooking.KindClass, request.Ct));
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Shopper)] async
            (Guid bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(bookingId, StudioAuth.Caller(user), ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService service) =>
        Results.Ok(await service.CancelAsync(request.Username, request.BookingId, StudioBooking.KindAppointment, request.Ct));
}

public record StudioTrainerQuery(bool IncludeInactive, CancellationToken Ct);

/// <summary>Front-desk operators see every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioTrainerQuery, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Shopper)] async
            (bool? includeInactive, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioTrainerQuery(includeInactive ?? false, ct), service))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioTrainerQuery request, StudioService service) =>
        Results.Ok(await service.ListTrainersAsync(request.IncludeInactive, request.Ct));
}

public class StudioAdminClassBookingRequest : BaseRequest
{
    /// <summary>The shopper eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, StudioAdminClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Shopper)] async
            (StudioAdminClassBookingRequest request, StudioService service, CancellationToken ct) =>
                await Handle(request, service, ct))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioAdminClassBookingRequest request, StudioService service) =>
        Handle(request, service, CancellationToken.None);

    private static async Task<IResult> Handle(StudioAdminClassBookingRequest request, StudioService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "shopper is required.");
        if (request.ClassId <= 0) throw new StudioException(400, "classId is required.");
        return Results.Ok(await service.BookClassAsync(request.Shopper.Trim(), request.ClassId, null, byStaff: true, ct));
    }
}
