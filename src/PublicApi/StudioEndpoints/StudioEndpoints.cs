using System;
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

internal static class StudioRequest
{
    /// <summary>The whole request, Mindbody calls included, is answered within this time (the mobile app gives up sooner than the SDK would).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static string Identity(HttpContext http) =>
        http.User.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token carries no user name.");

    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new StudioException(503, "The studio system did not answer in time; please try again.");
        }
    }
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start, per day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, BookClassRequest request) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.BookClassAsync(StudioRequest.Identity(http), request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, BookAppointmentRequest request) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.BookAppointmentAsync(StudioRequest.Identity(http), request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, long bookingId) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.CancelClassBookingAsync(StudioRequest.Identity(http), bookingId, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, long bookingId) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.CancelAppointmentBookingAsync(StudioRequest.Identity(http), bookingId, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk operators see every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A front-desk operator places a shopper in any class of the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, AdminBookClassRequest request) =>
                StudioRequest.RunAsync(http, async ct => Results.Ok(await studio.AdminBookClassAsync(request, ct))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
