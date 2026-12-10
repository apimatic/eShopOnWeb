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
/// A shopper books a one-to-one session
/// </summary>
public class BookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio) =>
            {
                var booking = await studio.BookAppointment(StudioUser.Name(user), request);
                return Results.Ok(new BookingResponse(request.CorrelationId())
                {
                    BookingId = booking.Id,
                    SessionTypeId = booking.SessionTypeId,
                    StartTime = booking.Start,
                    EndTime = booking.End
                });
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
