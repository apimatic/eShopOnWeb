using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using BlazorShared.Models;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Shared answer shape for studio endpoints: results as JSON, refusals as a 4xx with a reason.</summary>
internal static class StudioResults
{
    public static async Task<IResult> Handle(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (StudioException ex)
        {
            return new StudioErrorResult(ex.StatusCode, ex.Message, ex.RetryAfterSeconds);
        }
    }

    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    private sealed class StudioErrorResult(int status, string message, int? retryAfter) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = status;
            if (retryAfter is { } s)
                httpContext.Response.Headers.RetryAfter = s.ToString();
            return Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status).ExecuteAsync(httpContext);
        }
    }
}

public class StudioRequest<TBody> : BaseRequest
{
    public StudioRequest(ClaimsPrincipal user, TBody body)
    {
        User = StudioResults.UserName(user);
        Body = body;
    }

    public string? User { get; }
    public TBody Body { get; }
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, StudioRequest<(DateOnly? From, DateOnly? To)>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<(DateOnly? From, DateOnly? To)>(user, (from, to)), service, ct))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<(DateOnly? From, DateOnly? To)> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<(DateOnly? From, DateOnly? To)> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () => Results.Ok(await service.ListClassesAsync(request.Body.From, request.Body.To, ct)));
}

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, StudioRequest<(int? SessionType, DateOnly? From, DateOnly? To)>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int? sessionType, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<(int?, DateOnly?, DateOnly?)>(user, (sessionType, from, to)), service, ct))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<(int? SessionType, DateOnly? From, DateOnly? To)> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<(int? SessionType, DateOnly? From, DateOnly? To)> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () =>
        {
            var (type, from, to) = request.Body;
            if (type is null or <= 0) throw new StudioException(400, "sessionType is required.");
            if (from is null || to is null) throw new StudioException(400, "from and to dates are required.");
            return Results.Ok(await service.ListSlotsAsync(type.Value, from.Value, to.Value, ct));
        });
}

/// <summary>Books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, StudioRequest<ClassBookingBody>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ClassBookingBody body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<ClassBookingBody>(user, body), service, ct))
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<ClassBookingBody> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<ClassBookingBody> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () =>
        {
            if (string.IsNullOrEmpty(request.User)) return Results.Unauthorized();
            var booking = await service.BookClassAsync(request.User, request.Body, ct);
            return Results.Json(booking, statusCode: StatusCodes.Status201Created);
        });
}

/// <summary>Books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, StudioRequest<AppointmentBookingBody>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, AppointmentBookingBody body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<AppointmentBookingBody>(user, body), service, ct))
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<AppointmentBookingBody> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<AppointmentBookingBody> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () =>
        {
            if (string.IsNullOrEmpty(request.User)) return Results.Unauthorized();
            var booking = await service.BookAppointmentAsync(request.User, request.Body, ct);
            return Results.Json(booking, statusCode: StatusCodes.Status201Created);
        });
}

/// <summary>Cancels the caller's own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint<IResult, StudioRequest<long>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, long bookingId, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<long>(user, bookingId), service, ct))
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<long> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<long> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () =>
        {
            if (string.IsNullOrEmpty(request.User)) return Results.Unauthorized();
            await service.CancelClassBookingAsync(request.User, request.Body, ct);
            return Results.NoContent();
        });
}

/// <summary>Cancels the caller's own one-to-one session booking.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint<IResult, StudioRequest<long>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, long bookingId, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<long>(user, bookingId), service, ct))
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<long> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<long> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () =>
        {
            if (string.IsNullOrEmpty(request.User)) return Results.Unauthorized();
            await service.CancelAppointmentBookingAsync(request.User, request.Body, ct);
            return Results.NoContent();
        });
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioRequest<bool>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<bool>(user, true), service, ct))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<bool> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<bool> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () => Results.Ok(await service.ListTrainersAsync(ct)));
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, StudioRequest<AdminClassBookingBody>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, AdminClassBookingBody body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioRequest<AdminClassBookingBody>(user, body), service, ct))
            .Produces<BookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioRequest<AdminClassBookingBody> request, StudioService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static Task<IResult> HandleAsync(StudioRequest<AdminClassBookingBody> request, StudioService service, CancellationToken ct) =>
        StudioResults.Handle(async () =>
        {
            var booking = await service.BookClassForShopperAsync(request.Body, ct);
            return Results.Json(booking, statusCode: StatusCodes.Status201Created);
        });
}
