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

// The caller's identity and role come from the JWT (ClaimTypes.Name / ClaimTypes.Role); no endpoint takes
// the shopper's identity from the request, except the administrator's "book for a shopper".

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, StudioClassListEndpoint.Query, StudioService>
{
    public record Query(string? From, string? To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (string? from, string? to, StudioService studio, CancellationToken ct) =>
                    await HandleAsync(new Query(from, to, ct), studio))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Query request, StudioService studio) =>
        Results.Ok(await studio.ListClassesAsync(request.From, request.To, request.Ct));
}

/// <summary>Lists the times a session of one type can start, per day, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, StudioSlotListEndpoint.Query, StudioService>
{
    public record Query(int SessionTypeId, string? From, string? To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                    await HandleAsync(new Query(sessionTypeId, from, to, ct), studio))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Query request, StudioService studio) =>
        Results.Ok(await studio.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, StudioClassBookingEndpoint.Command, StudioService>
{
    public record Command(string? User, StudioClassBookingBody Body, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (StudioClassBookingBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    await HandleAsync(new Command(user.Identity?.Name, body, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Command request, StudioService studio) =>
        Results.Ok(await studio.BookClassAsync(request.User, request.Body, request.Ct));
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, StudioAppointmentBookingEndpoint.Command, StudioService>
{
    public record Command(string? User, StudioAppointmentBookingBody Body, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (StudioAppointmentBookingBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    await HandleAsync(new Command(user.Identity?.Name, body, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Command request, StudioService studio) =>
        Results.Ok(await studio.BookAppointmentAsync(request.User, request.Body, request.Ct));
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint<IResult, StudioClassCancelEndpoint.Command, StudioService>
{
    public record Command(string? User, string BookingId, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    await HandleAsync(new Command(user.Identity?.Name, bookingId, ct), studio))
            .Produces<StudioCancellationDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Command request, StudioService studio) =>
        Results.Ok(await studio.CancelClassBookingAsync(request.User, request.BookingId, request.Ct));
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint<IResult, StudioAppointmentCancelEndpoint.Command, StudioService>
{
    public record Command(string? User, string BookingId, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                    await HandleAsync(new Command(user.Identity?.Name, bookingId, ct), studio))
            .Produces<StudioCancellationDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Command request, StudioService studio) =>
        Results.Ok(await studio.CancelAppointmentBookingAsync(request.User, request.BookingId, request.Ct));
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, CancellationToken, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (StudioService studio, CancellationToken ct) => await HandleAsync(ct, studio))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken ct, StudioService studio) =>
        Results.Ok(await studio.ListTrainersAsync(ct));
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, StudioAdminClassBookingEndpoint.Command, StudioService>
{
    public record Command(StudioAdminClassBookingBody Body, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (StudioAdminClassBookingBody body, StudioService studio, CancellationToken ct) =>
                    await HandleAsync(new Command(body, ct), studio))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Command request, StudioService studio) =>
        Results.Ok(await studio.AdminBookClassAsync(request.Body, request.Ct));
}
