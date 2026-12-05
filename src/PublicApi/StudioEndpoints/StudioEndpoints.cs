using System;
using System.Security.Claims;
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
    public const string Shopper = "StudioShopper";

    /// <summary>The caller's identity comes from the JWT only, never from the request.</summary>
    public static string Username(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new StudioException(401, "Sign in to use the studio.");
}

/// <summary>GET /api/studio/classes - the classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, StudioReads reads, StudioBookings bookings, DateOnly? from, DateOnly? to) =>
            {
                var username = StudioAuth.Username(user);
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                var link = await bookings.FindLinkAsync(username, budget.Token);
                var result = await reads.ListClassesAsync(from, to, link?.MindbodyClientId, Guid.NewGuid(), budget.Token);
                return Results.Ok(result);
            })
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/slots - the times a one-to-one session can start.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioReads reads, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
            {
                if (sessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
                if (from is null || to is null) throw StudioException.BadRequest("'from' and 'to' dates are required.");
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                var result = await reads.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, Guid.NewGuid(), budget.Token);
                return Results.Ok(result);
            })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/class-bookings</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, StudioBookings bookings, ClassBookingBody body) =>
            {
                var username = StudioAuth.Username(user);
                if (body.ClassId is null) throw StudioException.BadRequest("classId is required.");
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                var result = await bookings.BookClassAsync(username, body.ClassId.Value, body, admin: false, Guid.NewGuid(), budget.Token);
                return Results.Ok(result);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/appointment-bookings</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, StudioBookings bookings, AppointmentBookingBody body) =>
            {
                var username = StudioAuth.Username(user);
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                var result = await bookings.BookAppointmentAsync(username, body, Guid.NewGuid(), budget.Token);
                return Results.Ok(result);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/class-bookings/{bookingId}</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, StudioBookings bookings, long bookingId) =>
            {
                var username = StudioAuth.Username(user);
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                await bookings.CancelClassBookingAsync(username, bookingId, budget.Token);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/appointment-bookings/{bookingId}</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, StudioBookings bookings, long bookingId) =>
            {
                var username = StudioAuth.Username(user);
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                await bookings.CancelAppointmentBookingAsync(username, bookingId, budget.Token);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/admin/trainers - front-desk operators only.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioReads reads) =>
            {
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                var result = await reads.ListTrainersAsync(Guid.NewGuid(), budget.Token);
                return Results.Ok(result);
            })
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/admin/class-bookings - an operator places a shopper in a class.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioBookings bookings, AdminClassBookingBody body) =>
            {
                if (string.IsNullOrWhiteSpace(body.Username)) throw StudioException.BadRequest("username (the shopper) is required.");
                if (body.ClassId is null) throw StudioException.BadRequest("classId is required.");
                using var budget = MindbodyGateway.StartBudget(http.RequestAborted);
                var result = await bookings.BookClassAsync(body.Username.Trim(), body.ClassId.Value, null, admin: true, Guid.NewGuid(), budget.Token);
                return Results.Ok(result);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
