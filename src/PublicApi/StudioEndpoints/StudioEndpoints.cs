using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared plumbing: the caller's identity from the JWT, the request time budget, and failure -> 4xx/5xx with a reason.</summary>
public static class StudioEndpointSupport
{
    public const string TAG = "StudioEndpoints";

    public static string? UserName(HttpContext http) => http.User.Identity?.Name;

    public static async Task<IResult> RunAsync<T>(HttpContext http, Func<CancellationToken, Task<T>> work)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(StudioServiceCollectionExtensions.RequestBudget);
        try
        {
            return Results.Ok(await work(budget.Token));
        }
        catch (StudioException ex)
        {
            return Failure(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Failure(504, "The studio service did not answer in time.");
        }
    }

    public static IResult Failure(int status, string reason) =>
        Results.Json(new { statusCode = status, message = reason }, statusCode: status);
}

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, (string? From, string? To), HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, HttpContext http, StudioService service) =>
                await HandleAsync((from, to), http, service))
            .Produces<StudioClassListDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync((string? From, string? To) request, HttpContext http, StudioService service) =>
        StudioEndpointSupport.RunAsync(http, ct => service.ListClassesAsync(request.From, request.To, ct));
}

/// <summary>Lists the times a session of a type can start, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, (int? SessionTypeId, string? From, string? To), HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, HttpContext http, StudioService service) =>
                await HandleAsync((sessionTypeId, from, to), http, service))
            .Produces<StudioSlotListDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync((int? SessionTypeId, string? From, string? To) request, HttpContext http, StudioService service) =>
        StudioEndpointSupport.RunAsync(http, ct => service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, ct));
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, ClassBookingRequest, HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, HttpContext http, StudioService service) =>
                await HandleAsync(request, http, service))
            .Produces<StudioBookingDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(ClassBookingRequest request, HttpContext http, StudioService service)
    {
        var user = StudioEndpointSupport.UserName(http);
        if (string.IsNullOrEmpty(user)) return Task.FromResult(Results.Unauthorized());
        return StudioEndpointSupport.RunAsync(http, ct => service.BookClassAsync(user, request, false, ct));
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, AppointmentBookingRequest, HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, HttpContext http, StudioService service) =>
                await HandleAsync(request, http, service))
            .Produces<StudioBookingDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(AppointmentBookingRequest request, HttpContext http, StudioService service)
    {
        var user = StudioEndpointSupport.UserName(http);
        if (string.IsNullOrEmpty(user)) return Task.FromResult(Results.Unauthorized());
        return StudioEndpointSupport.RunAsync(http, ct => service.BookAppointmentAsync(user, request, ct));
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint<IResult, long, HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, HttpContext http, StudioService service) =>
                await HandleAsync(bookingId, http, service))
            .Produces<StudioCancelDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(long bookingId, HttpContext http, StudioService service)
    {
        var user = StudioEndpointSupport.UserName(http);
        if (string.IsNullOrEmpty(user)) return Task.FromResult(Results.Unauthorized());
        return StudioEndpointSupport.RunAsync(http, ct => service.CancelClassBookingAsync(user, bookingId, ct));
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint<IResult, long, HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, HttpContext http, StudioService service) =>
                await HandleAsync(bookingId, http, service))
            .Produces<StudioCancelDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(long bookingId, HttpContext http, StudioService service)
    {
        var user = StudioEndpointSupport.UserName(http);
        if (string.IsNullOrEmpty(user)) return Task.FromResult(Results.Unauthorized());
        return StudioEndpointSupport.RunAsync(http, ct => service.CancelAppointmentBookingAsync(user, bookingId, ct));
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioService service) =>
                await HandleAsync(http, service))
            .Produces<StudioTrainerListDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(HttpContext http, StudioService service) =>
        StudioEndpointSupport.RunAsync(http, ct => service.ListTrainersAsync(ct));
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, AdminClassBookingRequest, HttpContext, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, HttpContext http, StudioService service) =>
                await HandleAsync(request, http, service))
            .Produces<StudioBookingDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(AdminClassBookingRequest request, HttpContext http, StudioService service) =>
        StudioEndpointSupport.RunAsync(http, async ct =>
        {
            var shopper = await service.ResolveShopperAsync(request.Shopper);
            return await service.BookClassAsync(shopper, request, true, ct);
        });
}
