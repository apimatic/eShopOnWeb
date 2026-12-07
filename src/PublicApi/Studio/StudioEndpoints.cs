using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioEndpoints
{
    public static void MapStudioEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (DateOnly? from, DateOnly? to, int? locationId, StudioBookingService service, CancellationToken ct) =>
            {
                return Results.Ok(await service.GetClassesAsync(from, to, locationId, ct));
            })
            .Produces<StudioClassesResponse>()
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int sessionTypeId, DateOnly? from, DateOnly? to, StudioBookingService service, CancellationToken ct) =>
            {
                return Results.Ok(await service.GetSlotsAsync(sessionTypeId, from, to, ct));
            })
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClassBookingRequest request, HttpContext httpContext, StudioBookingService service, CancellationToken ct) =>
            {
                var response = await service.BookClassAsync(CurrentUser(httpContext), request, ct);
                return Results.Created($"api/studio/class-bookings/{response.BookingId}", response);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (AppointmentBookingRequest request, HttpContext httpContext, StudioBookingService service, CancellationToken ct) =>
            {
                var response = await service.BookAppointmentAsync(CurrentUser(httpContext), request, ct);
                return Results.Created($"api/studio/appointment-bookings/{response.BookingId}", response);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (string bookingId, HttpContext httpContext, StudioBookingService service, CancellationToken ct) =>
            {
                await service.CancelClassAsync(CurrentUser(httpContext), bookingId, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (string bookingId, HttpContext httpContext, StudioBookingService service, CancellationToken ct) =>
            {
                await service.CancelAppointmentAsync(CurrentUser(httpContext), bookingId, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (StudioBookingService service, CancellationToken ct) =>
            {
                return Results.Ok(await service.GetTrainersAsync(ct));
            })
            .Produces<StudioTrainersResponse>()
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (AdminClassBookingRequest request, StudioBookingService service, CancellationToken ct) =>
            {
                var response = await service.AdminBookClassAsync(request.Shopper ?? string.Empty, request.ClassId, ct);
                return Results.Created($"api/studio/class-bookings/{response.BookingId}", response);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    private static string CurrentUser(HttpContext httpContext)
    {
        var name = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StudioApiException(401, "A signed-in shopper is required.");
        }

        return name;
    }
}

