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
/// Books a place in a class for the signed-in shopper.
/// </summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, StudioClassBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioClassBookingRequest request, StudioBookingService service, HttpContext http) =>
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

    public async Task<IResult> HandleAsync(StudioClassBookingRequest request, StudioBookingService service)
    {
        var booking = await service.BookClassAsync(request.Username, request, default);
        var response = StudioBookingResponse.From(request.CorrelationId(), booking);
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", response);
    }
}
