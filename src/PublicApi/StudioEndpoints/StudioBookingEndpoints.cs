using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioBookingService service, MindbodyGateway gateway, HttpContext http) =>
            {
                var username = StudioBookingService.NormalizeUser(user.Identity?.Name);
                return Results.Ok(await gateway.BoundedAsync(ct => service.BookClassAsync(username, request, ct), http.RequestAborted));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioBookingService service, MindbodyGateway gateway, HttpContext http) =>
            {
                var username = StudioBookingService.NormalizeUser(user.Identity?.Name);
                return Results.Ok(await gateway.BoundedAsync(ct => service.BookAppointmentAsync(username, request, ct), http.RequestAborted));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService service, MindbodyGateway gateway, HttpContext http) =>
            {
                var username = StudioBookingService.NormalizeUser(user.Identity?.Name);
                return Results.Ok(await gateway.BoundedAsync(ct => service.CancelClassBookingAsync(username, bookingId, ct), http.RequestAborted));
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService service, MindbodyGateway gateway, HttpContext http) =>
            {
                var username = StudioBookingService.NormalizeUser(user.Identity?.Name);
                return Results.Ok(await gateway.BoundedAsync(ct => service.CancelAppointmentBookingAsync(username, bookingId, ct), http.RequestAborted));
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, StudioBookingService service, MindbodyGateway gateway, HttpContext http) =>
                Results.Ok(await gateway.BoundedAsync(ct => service.BookClassForShopperAsync(request, ct), http.RequestAborted)))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
