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

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Administrators = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT, never from the request.</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StudioException(System.Net.HttpStatusCode.Unauthorized, "The token carries no user name.");
        }

        return name;
    }
}

public record ClassListRequest(string? From, string? To, CancellationToken Ct);

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class ClassListEndpoint : IEndpoint<IResult, ClassListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (string? from, string? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new ClassListRequest(from, to, ct), service))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ClassListRequest request, StudioService service) =>
        Results.Ok(await service.ListClassesAsync(request.From, request.To, request.Ct));
}

public record SlotListRequest(int? SessionTypeId, string? From, string? To, CancellationToken Ct);

/// <summary>Lists the times a session of a type can start, day by day.</summary>
public class SlotListEndpoint : IEndpoint<IResult, SlotListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new SlotListRequest(sessionTypeId, from, to, ct), service))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(SlotListRequest request, StudioService service) =>
        Results.Ok(await service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
}

public record ClassBookingCommand(string UserName, ClassBookingRequest Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a class.</summary>
public class ClassBookingEndpoint : IEndpoint<IResult, ClassBookingCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (ClassBookingRequest body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new ClassBookingCommand(StudioAuth.UserName(user), body, ct), service))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ClassBookingCommand request, StudioService service) =>
        Results.Ok(await service.BookClassAsync(request.UserName, request.Body, request.Ct));
}

public record AppointmentBookingCommand(string UserName, AppointmentBookingRequest Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class AppointmentBookingEndpoint : IEndpoint<IResult, AppointmentBookingCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (AppointmentBookingRequest body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new AppointmentBookingCommand(StudioAuth.UserName(user), body, ct), service))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AppointmentBookingCommand request, StudioService service) =>
        Results.Ok(await service.BookAppointmentAsync(request.UserName, request.Body, request.Ct));
}

public record CancelBookingCommand(string UserName, long BookingId, CancellationToken Ct);

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class CancelClassBookingEndpoint : IEndpoint<IResult, CancelBookingCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new CancelBookingCommand(StudioAuth.UserName(user), bookingId, ct), service))
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingCommand request, StudioService service)
    {
        await service.CancelClassBookingAsync(request.UserName, request.BookingId, request.Ct);
        return Results.NoContent();
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class CancelAppointmentBookingEndpoint : IEndpoint<IResult, CancelBookingCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new CancelBookingCommand(StudioAuth.UserName(user), bookingId, ct), service))
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingCommand request, StudioService service)
    {
        await service.CancelAppointmentBookingAsync(request.UserName, request.BookingId, request.Ct);
        return Results.NoContent();
    }
}

public record TrainerListRequest(CancellationToken Ct);

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class TrainerListEndpoint : IEndpoint<IResult, TrainerListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Administrators, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioService service, CancellationToken ct) =>
                await HandleAsync(new TrainerListRequest(ct), service))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(TrainerListRequest request, StudioService service) =>
        Results.Ok(await service.ListTrainersAsync(request.Ct));
}

public record AdminClassBookingCommand(AdminClassBookingRequest Body, CancellationToken Ct);

/// <summary>Front-desk operator places a shopper in any class of the timetable.</summary>
public class AdminClassBookingEndpoint : IEndpoint<IResult, AdminClassBookingCommand, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Administrators, AuthenticationSchemes = StudioAuth.Scheme)] async
            (AdminClassBookingRequest body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new AdminClassBookingCommand(body, ct), service))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminClassBookingCommand request, StudioService service) =>
        Results.Ok(await service.BookClassForShopperAsync(request.Body, request.Ct));
}
