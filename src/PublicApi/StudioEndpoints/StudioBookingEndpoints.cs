using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Books a place in a class for the signed-in shopper
/// </summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioClassRequest request, StudioBookingService bookings, HttpContext http) =>
            {
                using var budget = StudioBudget.ForWrite();
                var result = await bookings.BookClassAsync(StudioUser.Name(http.User), request.ClassId, request, false, budget.Token);
                return Results.Ok(result);
            })
            .Produces<ClassBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Books a one-to-one session for the signed-in shopper
/// </summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioAppointmentRequest request, StudioBookingService bookings, HttpContext http) =>
            {
                using var budget = StudioBudget.ForWrite();
                var result = await bookings.BookAppointmentAsync(StudioUser.Name(http.User), request, budget.Token);
                return Results.Ok(result);
            })
            .Produces<AppointmentBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Cancels the signed-in shopper's own place in a class
/// </summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, StudioBookingService bookings, HttpContext http) =>
            {
                if (!int.TryParse(bookingId, out var classId) || classId <= 0)
                {
                    throw StudioException.NotFound("There is no such booking.");
                }
                using var budget = StudioBudget.ForWrite();
                await bookings.CancelClassAsync(StudioUser.Name(http.User), classId, budget.Token);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Cancels the signed-in shopper's own one-to-one session
/// </summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, StudioBookingService bookings, HttpContext http) =>
            {
                if (!long.TryParse(bookingId, out var id) || id <= 0)
                {
                    throw StudioException.NotFound("There is no such booking.");
                }
                using var budget = StudioBudget.ForWrite();
                await bookings.CancelAppointmentAsync(StudioUser.Name(http.User), id, budget.Token);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Lists every trainer with all their contact details (front desk only)
/// </summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioCatalogService catalog, HttpContext http) =>
            {
                using var budget = StudioBudget.ForRead(http.RequestAborted);
                return Results.Ok(await catalog.ListTrainersAsync(budget.Token));
            })
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Places a shopper in any class of the timetable (front desk only)
/// </summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookStudioClassRequest request, StudioBookingService bookings) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                {
                    throw StudioException.BadRequest("'shopper' is required.");
                }
                using var budget = StudioBudget.ForWrite();
                var result = await bookings.BookClassAsync(request.Shopper, request.ClassId, request, true, budget.Token);
                return Results.Ok(result);
            })
            .Produces<ClassBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

internal static class StudioUser
{
    /// <summary>The signed-in user's name, from the JWT.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(401, "The token carries no user name.");
}
