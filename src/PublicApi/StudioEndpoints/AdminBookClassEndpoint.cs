using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A front-desk operator places a shopper in any class in the timetable
/// </summary>
public class AdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, StudioService studio) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    throw StudioException.BadRequest("shopper is required.");
                var booking = await studio.AdminBookClass(request.Shopper, request.ClassId);
                return Results.Ok(new BookingResponse(request.CorrelationId())
                {
                    BookingId = booking.Id,
                    ClassId = booking.ClassId,
                    StartTime = booking.Start,
                    EndTime = booking.End
                });
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
