using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Books the signed-in shopper into a one-to-one session
/// </summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, StudioBookAppointmentRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest body, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioBookAppointmentRequest
                {
                    Body = body,
                    User = StudioRequest.UserName(user),
                    Cancellation = ct
                }, service);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioBookAppointmentRequest request, StudioService service)
    {
        if (string.IsNullOrWhiteSpace(request.User)) return Results.Unauthorized();
        var booking = await service.BookAppointment(request.User, request.Body, request.Cancellation);
        return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
    }
}
