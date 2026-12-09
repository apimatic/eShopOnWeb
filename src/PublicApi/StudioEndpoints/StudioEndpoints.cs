using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>List the studio's classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, (DateOnly? From, DateOnly? To, CancellationToken Ct), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
                await HandleAsync((from, to, ct), service))
            .Produces<StudioClassDto[]>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((DateOnly? From, DateOnly? To, CancellationToken Ct) request, StudioService service) =>
        StudioEndpointHelper.Run(request.Ct, async () => Results.Ok(await service.ListClasses(request.From, request.To, request.Ct)));
}

/// <summary>List the times a session of a type can start, day by day.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, (int? SessionTypeId, DateOnly? From, DateOnly? To, CancellationToken Ct), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, int? sessionType, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
                await HandleAsync((sessionTypeId ?? sessionType, from, to, ct), service))
            .Produces<StudioSlotDto[]>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((int? SessionTypeId, DateOnly? From, DateOnly? To, CancellationToken Ct) request, StudioService service) =>
        StudioEndpointHelper.Run(request.Ct, async () =>
            Results.Ok(await service.ListSlots(request.SessionTypeId, request.From, request.To, request.Ct)));
}

/// <summary>Book a place in a class.</summary>
public class StudioBookClassEndpoint : IEndpoint<IResult, (ClaimsPrincipal User, BookClassBody Body, CancellationToken Ct), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassBody body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync((user, body, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((ClaimsPrincipal User, BookClassBody Body, CancellationToken Ct) request, StudioService service) =>
        StudioEndpointHelper.Run(request.Ct, async () =>
        {
            var userName = StudioEndpointHelper.UserName(request.User);
            if (request.Body?.ClassId is not int classId) throw StudioException.BadRequest("'classId' is required.");
            return StudioEndpointHelper.Json(await service.BookClass(userName, classId, request.Body, request.Ct));
        });
}

/// <summary>Book a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, (ClaimsPrincipal User, BookAppointmentBody Body, CancellationToken Ct), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentBody body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync((user, body, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((ClaimsPrincipal User, BookAppointmentBody Body, CancellationToken Ct) request, StudioService service) =>
        StudioEndpointHelper.Run(request.Ct, async () =>
        {
            var userName = StudioEndpointHelper.UserName(request.User);
            var body = request.Body;
            if (body?.SessionTypeId is not int sessionTypeId) throw StudioException.BadRequest("'sessionTypeId' is required.");
            if (body.StartTime is not DateTimeOffset start) throw StudioException.BadRequest("'startTime' is required (ISO-8601 with offset).");
            return StudioEndpointHelper.Json(await service.BookAppointment(userName, sessionTypeId, start, body.StaffId, body, request.Ct));
        });
}

/// <summary>Cancel the caller's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint<IResult, (ClaimsPrincipal User, long BookingId, CancellationToken Ct), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync((user, bookingId, ct), service))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((ClaimsPrincipal User, long BookingId, CancellationToken Ct) request, StudioService service) =>
        StudioEndpointHelper.Run(request.Ct, async () =>
            StudioEndpointHelper.Json(await service.CancelClassBooking(StudioEndpointHelper.UserName(request.User), request.BookingId, request.Ct)));
}

/// <summary>Cancel the caller's own one-to-one session.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint<IResult, (ClaimsPrincipal User, long BookingId, CancellationToken Ct), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync((user, bookingId, ct), service))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((ClaimsPrincipal User, long BookingId, CancellationToken Ct) request, StudioService service) =>
        StudioEndpointHelper.Run(request.Ct, async () =>
            StudioEndpointHelper.Json(await service.CancelAppointmentBooking(StudioEndpointHelper.UserName(request.User), request.BookingId, request.Ct)));
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, CancellationToken, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService service, CancellationToken ct) => await HandleAsync(ct, service))
            .Produces<StudioTrainerDto[]>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(CancellationToken ct, StudioService service) =>
        StudioEndpointHelper.Run(ct, async () => Results.Ok(await service.ListTrainers(ct)));
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, (AdminBookClassBody Body, CancellationToken Ct), StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassBody body, StudioService service, CancellationToken ct) => await HandleAsync((body, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync((AdminBookClassBody Body, CancellationToken Ct) request, StudioService service) =>
        StudioEndpointHelper.Run(request.Ct, async () =>
        {
            var body = request.Body;
            if (string.IsNullOrWhiteSpace(body?.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
            if (body.ClassId is not int classId) throw StudioException.BadRequest("'classId' is required.");
            return StudioEndpointHelper.Json(await service.AdminBookClass(body.Shopper!, classId, request.Ct));
        });
}
