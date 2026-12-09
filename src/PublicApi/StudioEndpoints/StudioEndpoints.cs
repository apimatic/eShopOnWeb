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

/// <summary>Shared plumbing: total time budget per request and one mapping from studio failures to 4xx/5xx answers.</summary>
internal static class StudioRun
{
    public static async Task<IResult> Async<T>(HttpContext http, Func<CancellationToken, Task<T>> work)
    {
        using var budget = MindbodyGateway.Bound(http.RequestAborted);
        try
        {
            return Results.Ok(await work(budget.Token));
        }
        catch (StudioException ex)
        {
            return Results.Json(new ErrorBody(ex.Message), statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new ErrorBody("The studio did not answer in time."), statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }

    public static string? Name(ClaimsPrincipal user) => user.Identity?.Name;
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                    StudioRun.Async(http, ct => studio.ListClassesAsync(from, to, ct)))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                    StudioRun.Async(http, ct => studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, BookClassRequest request) =>
                    StudioRun.Async(http, ct => studio.BookClassAsync(StudioRun.Name(user), request, ct)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, BookAppointmentRequest request) =>
                    StudioRun.Async(http, ct => studio.BookAppointmentAsync(StudioRun.Name(user), request, ct)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, string bookingId) =>
                    StudioRun.Async(http, ct => studio.CancelClassBookingAsync(StudioRun.Name(user), bookingId, ct)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, StudioService studio, string bookingId) =>
                    StudioRun.Async(http, ct => studio.CancelAppointmentBookingAsync(StudioRun.Name(user), bookingId, ct)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio) =>
                    StudioRun.Async(http, ct => studio.TrainersAsync(ct)))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, AdminBookClassRequest request) =>
                    StudioRun.Async(http, ct => studio.AdminBookClassAsync(request, ct)))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
