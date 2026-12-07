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
/// Books a one-to-one session for the signed-in shopper.
/// </summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, StudioAppointmentBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAppointmentBookingRequest request, StudioBookingService service, HttpContext http) =>
            {
                var username = http.User.FindFirst(ClaimTypes.Name)?.Value;
                if (string.IsNullOrWhiteSpace(username))
                {
                    return Results.Unauthorized();
                }

                request.Username = username;
                return await HandleAsync(request, service);
            })
            .Produces<StudioBookingResponse>(201)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAppointmentBookingRequest request, StudioBookingService service)
    {
        var booking = await service.BookAppointmentAsync(request.Username, request, default);
        var response = StudioBookingResponse.From(request.CorrelationId(), booking);
        return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", response);
    }
}
