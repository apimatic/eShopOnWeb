using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await StudioEndpointSupport.WithBudgetAsync(ct, t => studio.ListClassesAsync(from, to, t))))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, DateOnly from, DateOnly to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await StudioEndpointSupport.WithBudgetAsync(ct, t => studio.ListSlotsAsync(sessionTypeId, from, to, t))))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
                var booking = await StudioEndpointSupport.WithBudgetAsync(ct,
                    t => studio.BookClassAsync(StudioEndpointSupport.UserName(user), request.ClassId, request, admin: false, t));
                return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                if (request.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
                if (request.LocationId <= 0) throw StudioException.BadRequest("locationId is required.");
                if (request.StartTime is null) throw StudioException.BadRequest("startTime is required (ISO-8601 with its UTC offset).");
                var booking = await StudioEndpointSupport.WithBudgetAsync(ct,
                    t => studio.BookAppointmentAsync(StudioEndpointSupport.UserName(user), request.SessionTypeId,
                        request.StartTime.Value, request.LocationId, request.StaffId, request, t));
                return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                await StudioEndpointSupport.WithBudgetAsync(ct, async t =>
                {
                    await studio.CancelClassBookingAsync(StudioEndpointSupport.UserName(user), bookingId, t);
                    return true;
                });
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                await StudioEndpointSupport.WithBudgetAsync(ct, async t =>
                {
                    await studio.CancelAppointmentBookingAsync(StudioEndpointSupport.UserName(user), bookingId, t);
                    return true;
                });
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (bool? includeInactive, StudioService studio, CancellationToken ct) =>
                Results.Ok(await StudioEndpointSupport.WithBudgetAsync(ct, t => studio.ListTrainersAsync(includeInactive ?? false, t))))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("shopper is required.");
                if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
                var booking = await StudioEndpointSupport.WithBudgetAsync(ct,
                    t => studio.BookClassAsync(request.Shopper, request.ClassId, request, admin: true, t));
                return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
