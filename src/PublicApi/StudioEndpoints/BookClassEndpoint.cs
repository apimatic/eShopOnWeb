using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A shopper books a place in a class
/// </summary>
public class BookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio) =>
            {
                var booking = await studio.BookClass(StudioUser.Name(user), request);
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
