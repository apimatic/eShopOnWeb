using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Cancels the signed-in shopper's appointment booking.
/// </summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint<IResult, StudioCancelBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, StudioBookingService service, HttpContext http) =>
            {
                var username = http.User.FindFirst(ClaimTypes.Name)?.Value;
                if (string.IsNullOrWhiteSpace(username))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new StudioCancelBookingRequest
                {
                    BookingId = bookingId,
                    Username = username
                }, service);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelBookingRequest request, StudioBookingService service)
    {
        var booking = await service.CancelAppointmentAsync(request.Username, request.BookingId, default);
        return Results.Ok(StudioBookingResponse.From(request.CorrelationId(), booking));
    }
}
