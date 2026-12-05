using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (BookClassRequest request, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c =>
                    Results.Ok(await bookings.BookClassAsync(StudioHttp.UserName(user), request, c))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c =>
                    Results.Ok(await bookings.BookAppointmentAsync(StudioHttp.UserName(user), request, c))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c =>
                {
                    await bookings.CancelClassBookingAsync(StudioHttp.UserName(user), bookingId, c);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, ClaimsPrincipal user, StudioBookings bookings, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c =>
                {
                    await bookings.CancelAppointmentBookingAsync(StudioHttp.UserName(user), bookingId, c);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (AdminBookClassRequest request, StudioBookings bookings, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c => Results.Ok(await bookings.AdminBookClassAsync(request, c))))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
