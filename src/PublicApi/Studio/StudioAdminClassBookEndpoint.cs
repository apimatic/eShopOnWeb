using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Places a shopper in any class of the timetable (front desk).
/// </summary>
public class StudioAdminClassBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, HttpContext http, MindbodyGateway mb, StudioClientService clients, StudioBookingService bookings) =>
        {
            return await StudioEndpoint.RunAsync(http, mb, write: true, async ct =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    throw new StudioException(400, "shopper is required.");
                var shopper = await clients.FindUserAsync(request.Shopper, 404, "No such shopper.");
                return Results.Ok(await bookings.BookClassAsync(shopper, request.ClassId, request.Profile, asStaff: true, ct));
            });
        })
            .WithTags("StudioEndpoints");
    }
}
