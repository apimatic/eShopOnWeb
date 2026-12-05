using System;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Runs an endpoint body under one total deadline and turns refusals into 4xx answers with a reason.</summary>
public static class StudioRun
{
    /// <summary>Total time one request may take, across every call it makes to the studio.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    public static async Task<IResult> ExecuteAsync(HttpContext http, Func<CancellationToken, Task<IResult>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (StudioException ex)
        {
            return Refusal(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Refusal(HttpStatusCode.ServiceUnavailable, "The studio took too long to answer; it is safe to send the request again.");
        }
    }

    public static IResult Refusal(HttpStatusCode status, string reason) =>
        Results.Json(new { statusCode = (int)status, message = reason }, statusCode: (int)status);
}

/// <summary>Feature 1: list the classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, string? from, string? to, StudioCatalogService catalog) =>
                StudioRun.ExecuteAsync(http, async ct => Results.Ok(await catalog.ListClassesAsync(from, to, ct))))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Feature 2: the times a session of one type can start, per day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, int? sessionTypeId, int? sessionType, string? from, string? to, StudioCatalogService catalog) =>
                StudioRun.ExecuteAsync(http, async ct => Results.Ok(await catalog.ListSlotsAsync(sessionTypeId ?? sessionType, from, to, ct))))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Feature 3: book a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, ClassBookingRequest request, StudioBookingService bookings) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var userName = StudioRun.UserName(user);
                    if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
                    return Results.Json(await bookings.BookClassAsync(userName, request.ClassId, request, operatorView: false, ct), statusCode: 201);
                }))
            .Produces<StudioBookingResponse>(201)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Feature 3: book a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, AppointmentBookingRequest request, StudioBookingService bookings) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var userName = StudioRun.UserName(user);
                    if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
                    return Results.Json(await bookings.BookAppointmentAsync(userName, request.SessionTypeId, request.StartTime, request.StaffId, request, ct), statusCode: 201);
                }))
            .Produces<StudioBookingResponse>(201)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Feature 4: cancel the caller's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, long bookingId, StudioBookingService bookings) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var userName = StudioRun.UserName(user);
                    if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
                    return Results.Ok(await bookings.CancelClassAsync(userName, bookingId, ct));
                }))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Feature 4: cancel the caller's own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, ClaimsPrincipal user, long bookingId, StudioBookingService bookings) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var userName = StudioRun.UserName(user);
                    if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
                    return Results.Ok(await bookings.CancelAppointmentAsync(userName, bookingId, ct));
                }))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Feature 5: front-desk view of every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, bool? includeInactive, StudioCatalogService catalog) =>
                StudioRun.ExecuteAsync(http, async ct => Results.Ok(await catalog.ListTrainersAsync(includeInactive ?? false, ct))))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Feature 6: a front-desk operator places a shopper in any class on the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, AdminClassBookingRequest request, UserManager<ApplicationUser> users, StudioBookingService bookings) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
                    var shopper = await users.FindByNameAsync(request.Shopper.Trim()) ?? await users.FindByEmailAsync(request.Shopper.Trim())
                        ?? throw StudioException.NotFound("Shopper not found.");
                    return Results.Json(await bookings.BookClassAsync(shopper.UserName!, request.ClassId, request, operatorView: true, ct), statusCode: 201);
                }))
            .Produces<StudioBookingResponse>(201)
            .WithTags("StudioEndpoints");
    }
}
