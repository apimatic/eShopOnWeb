using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Books the signed-in shopper into a one-to-one session. The first booking also carries the details the studio asks of a new client.
/// </summary>
public class BookAppointmentEndpoint : IEndpoint<IResult, StudioRequest<BookAppointmentRequest>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BookAppointmentRequest request, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioRequest<BookAppointmentRequest> { UserName = user.Identity?.Name ?? string.Empty, Body = request, Cancel = ct }, studio);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioRequest<BookAppointmentRequest> request, StudioService studio)
    {
        var (booking, replayed) = await studio.BookAppointmentAsync(request.UserName, request.Body, request.Cancel);
        return replayed ? Results.Ok(booking) : Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
    }
}
