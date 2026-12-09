using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, [FromQuery] string? from, [FromQuery] string? to, [FromQuery] int? locationId,
                StudioCatalog catalog, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, ct => catalog.ListClassesAsync(from, to, locationId, ct)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start, between two dates.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, [FromQuery] int? sessionTypeId, [FromQuery] string? from, [FromQuery] string? to,
                StudioCatalog catalog, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, ct => catalog.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, ClassBookingRequest request, StudioBookingService bookings, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, ct => bookings.BookClassAsync(
                    StudioEndpointHelper.UserName(user), request.ClassId, StudioEndpointHelper.Any(request) ? request : null, false, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, AppointmentBookingRequest request, StudioBookingService bookings, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, ct => bookings.BookAppointmentAsync(
                    StudioEndpointHelper.UserName(user), request.SessionTypeId, request.LocationId, request.StaffId, request.StartTime,
                    StudioEndpointHelper.Any(request) ? request : null, ct)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, string bookingId, StudioBookingService bookings, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, async ct =>
                {
                    await bookings.CancelClassBookingAsync(StudioEndpointHelper.UserName(user), bookingId, ct);
                    return new StudioCancelResponse(bookingId, "Cancelled");
                }))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, string bookingId, StudioBookingService bookings, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, async ct =>
                {
                    await bookings.CancelAppointmentBookingAsync(StudioEndpointHelper.UserName(user), bookingId, ct);
                    return new StudioCancelResponse(bookingId, "Cancelled");
                }))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, [FromQuery] bool? includeInactive, StudioCatalog catalog, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, ct => catalog.ListTrainersAsync(includeInactive ?? false, ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, AdminClassBookingRequest request, StudioBookingService bookings, MindbodyGateway gateway) =>
                await StudioEndpointHelper.RunAsync(http, gateway, ct =>
                {
                    if (string.IsNullOrWhiteSpace(request.Shopper))
                        throw new StudioException(400, "shopper (the user name of the shopper) is required.");
                    return bookings.BookClassAsync(request.Shopper, request.ClassId, null, true, ct);
                }))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
