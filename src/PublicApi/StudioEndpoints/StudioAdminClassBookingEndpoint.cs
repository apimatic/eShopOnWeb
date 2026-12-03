using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Places a shopper in any class in the timetable (front desk)
/// </summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (StudioAdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
            {
                var booking = await studio.AdminBookClassAsync(request.ResolvedShopper, request.ClassId, ct);
                return booking.AlreadyBooked
                    ? Results.Ok(booking)
                    : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
