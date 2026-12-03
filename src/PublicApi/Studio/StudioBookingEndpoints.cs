using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>POST /api/studio/class-bookings</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioClassBookingRequest request, HttpContext http, StudioBookingService bookings) =>
            {
                var user = StudioEndpointHelpers.UserName(http.User);
                if (string.IsNullOrEmpty(user)) return Results.Unauthorized();
                return await StudioEndpointHelpers.Run(http, async ct =>
                {
                    var dto = await bookings.BookClass(user, request, ct);
                    return Results.Created($"api/studio/class-bookings/{dto.BookingId}", dto);
                });
            })
            .Produces<StudioBookingDto>(201)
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
            (StudioAppointmentBookingRequest request, HttpContext http, StudioBookingService bookings) =>
            {
                var user = StudioEndpointHelpers.UserName(http.User);
                if (string.IsNullOrEmpty(user)) return Results.Unauthorized();
                return await StudioEndpointHelpers.Run(http, async ct =>
                {
                    var dto = await bookings.BookAppointment(user, request, ct);
                    return Results.Created($"api/studio/appointment-bookings/{dto.BookingId}", dto);
                });
            })
            .Produces<StudioBookingDto>(201)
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
            (string bookingId, HttpContext http, StudioBookingService bookings) =>
            {
                var user = StudioEndpointHelpers.UserName(http.User);
                if (string.IsNullOrEmpty(user)) return Results.Unauthorized();
                if (!long.TryParse(bookingId, out var id) || id <= 0) return StudioEndpointHelpers.Bad("bookingId must be a number.");
                return await StudioEndpointHelpers.Run(http, async ct =>
                    Results.Ok(await bookings.CancelClassBooking(user, id, ct)));
            })
            .Produces<StudioBookingService.CancelResult>()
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
            (string bookingId, HttpContext http, StudioBookingService bookings) =>
            {
                var user = StudioEndpointHelpers.UserName(http.User);
                if (string.IsNullOrEmpty(user)) return Results.Unauthorized();
                if (!long.TryParse(bookingId, out var id) || id <= 0) return StudioEndpointHelpers.Bad("bookingId must be a number.");
                return await StudioEndpointHelpers.Run(http, async ct =>
                    Results.Ok(await bookings.CancelAppointmentBooking(user, id, ct)));
            })
            .Produces<StudioBookingService.CancelResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/admin/class-bookings (administrators only)</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingRequest request, HttpContext http, StudioBookingService bookings) =>
                await StudioEndpointHelpers.Run(http, async ct =>
                {
                    var dto = await bookings.BookClassAsAdmin(request, ct);
                    return Results.Created($"api/studio/class-bookings/{dto.BookingId}", dto);
                }))
            .Produces<StudioBookingDto>(201)
            .WithTags("StudioEndpoints");
    }
}
