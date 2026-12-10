using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Places a shopper in any class in the timetable (front-desk operators only)
/// </summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.UserName))
                    throw StudioException.BadRequest("userName (the shopper) is required.");
                var (booking, created) = await studio.BookClassForShopperAsync(request.UserName.Trim(), request.ClassId, ct);
                return created ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}
