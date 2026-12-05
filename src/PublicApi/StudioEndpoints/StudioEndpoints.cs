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

public record StudioClassesRequest(string? From, string? To, CancellationToken Ct);

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassesEndpoint : IEndpoint<IResult, StudioClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioClassesRequest(from, to, ct), service))
            .Produces<StudioClassesDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassesRequest request, StudioService service)
        => Results.Ok(await service.ListClassesAsync(request.From, request.To, request.Ct));
}

public record StudioSlotsRequest(int? SessionTypeId, string? From, string? To, CancellationToken Ct);

/// <summary>Lists the times a session of a session type can start on each day of a range.</summary>
public class StudioSlotsEndpoint : IEndpoint<IResult, StudioSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioSlotsRequest(sessionTypeId, from, to, ct), service))
            .Produces<StudioSlotsDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioSlotsRequest request, StudioService service)
        => Results.Ok(await service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
}

public record StudioBookClassRequest(string? UserName, BookClassBody Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioBookClassEndpoint : IEndpoint<IResult, StudioBookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassBody body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioBookClassRequest(user.Identity?.Name, body, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioBookClassRequest request, StudioService service)
    {
        var (booking, created) = await service.BookClassAsync(request.UserName, request.Body, request.Ct);
        return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    }
}

public record StudioBookAppointmentRequest(string? UserName, BookAppointmentBody Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, StudioBookAppointmentRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentBody body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioBookAppointmentRequest(user.Identity?.Name, body, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioBookAppointmentRequest request, StudioService service)
    {
        var (booking, created) = await service.BookAppointmentAsync(request.UserName, request.Body, request.Ct);
        return created ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    }
}

public record StudioCancelRequest(string? UserName, long BookingId, CancellationToken Ct);

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioCancelClassEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(user.Identity?.Name, bookingId, ct), service))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService service)
        => Results.Ok(await service.CancelClassBookingAsync(request.UserName, request.BookingId, request.Ct));
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioCancelAppointmentEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(user.Identity?.Name, bookingId, ct), service))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService service)
        => Results.Ok(await service.CancelAppointmentBookingAsync(request.UserName, request.BookingId, request.Ct));
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint<IResult, CancellationToken, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService service, CancellationToken ct) => await HandleAsync(ct, service))
            .Produces<StudioTrainersDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken ct, StudioService service)
        => Results.Ok(await service.ListTrainersAsync(ct));
}

public record StudioAdminBookRequest(AdminBookClassBody Body, CancellationToken Ct);

/// <summary>Front desk: place a shopper in any class of the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, StudioAdminBookRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassBody body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioAdminBookRequest(body, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminBookRequest request, StudioService service)
    {
        var (booking, created) = await service.AdminBookClassAsync(request.Body, request.Ct);
        return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
    }
}
