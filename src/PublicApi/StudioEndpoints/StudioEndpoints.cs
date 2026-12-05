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

/// <summary>The caller's identity comes from the JWT, never from the request.</summary>
public static class StudioCaller
{
    public static string Name(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name ? name
        : user.Identity?.Name is { Length: > 0 } identity ? identity
        : throw new StudioException(401, "not_signed_in", "Sign in to use the studio.");
}

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

public record ClassesQuery(string? From, string? To, CancellationToken Ct);
public record SlotsQuery(int? SessionTypeId, string? From, string? To, CancellationToken Ct);
public record BookClassCommand(string User, BookClassRequest Body, CancellationToken Ct);
public record BookAppointmentCommand(string User, BookAppointmentRequest Body, CancellationToken Ct);
public record CancelCommand(string User, long BookingId, CancellationToken Ct);
public record AdminBookCommand(AdminBookClassRequest Body, CancellationToken Ct);
public record TrainersQuery(CancellationToken Ct);

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassesEndpoint : IEndpoint<IResult, ClassesQuery, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (string? from, string? to, StudioService service, HttpContext http) =>
                await HandleAsync(new ClassesQuery(from, to, http.RequestAborted), service))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ClassesQuery q, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.ListClassesAsync(q.From, q.To, ct), q.Ct));
}

/// <summary>Lists the times a session of a type can start, day by day.</summary>
public class StudioSlotsEndpoint : IEndpoint<IResult, SlotsQuery, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService service, HttpContext http) =>
                await HandleAsync(new SlotsQuery(sessionTypeId, from, to, http.RequestAborted), service))
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(SlotsQuery q, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.ListSlotsAsync(q.SessionTypeId, q.From, q.To, ct), q.Ct));
}

/// <summary>Books a place in a class.</summary>
public class StudioBookClassEndpoint : IEndpoint<IResult, BookClassCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService service, HttpContext http) =>
                await HandleAsync(new BookClassCommand(StudioCaller.Name(user), request, http.RequestAborted), service))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookClassCommand c, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.BookClassAsync(c.User, c.Body, ct), c.Ct));
}

/// <summary>Books a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, BookAppointmentCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService service, HttpContext http) =>
                await HandleAsync(new BookAppointmentCommand(StudioCaller.Name(user), request, http.RequestAborted), service))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookAppointmentCommand c, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.BookAppointmentAsync(c.User, c.Body, ct), c.Ct));
}

/// <summary>Cancels the caller's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint<IResult, CancelCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, HttpContext http) =>
                await HandleAsync(new CancelCommand(StudioCaller.Name(user), bookingId, http.RequestAborted), service))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelCommand c, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.CancelClassBookingAsync(c.User, c.BookingId, ct), c.Ct));
}

/// <summary>Cancels the caller's own one-to-one session booking.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint<IResult, CancelCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, HttpContext http) =>
                await HandleAsync(new CancelCommand(StudioCaller.Name(user), bookingId, http.RequestAborted), service))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelCommand c, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.CancelAppointmentBookingAsync(c.User, c.BookingId, ct), c.Ct));
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint<IResult, TrainersQuery, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioService service, HttpContext http) =>
                await HandleAsync(new TrainersQuery(http.RequestAborted), service))
            .Produces<StudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(TrainersQuery q, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.ListTrainersAsync(ct), q.Ct));
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, AdminBookCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] async
            (AdminBookClassRequest request, StudioService service, HttpContext http) =>
                await HandleAsync(new AdminBookCommand(request, http.RequestAborted), service))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminBookCommand c, StudioService service) =>
        Results.Ok(await service.BoundedAsync(ct => service.AdminBookClassAsync(c.Body, ct), c.Ct));
}
