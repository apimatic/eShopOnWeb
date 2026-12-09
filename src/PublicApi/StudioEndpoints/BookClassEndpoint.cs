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
/// Books the signed-in shopper into a class. The first booking also carries the details the studio asks of a new client.
/// </summary>
public class BookClassEndpoint : IEndpoint<IResult, StudioRequest<BookClassRequest>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BookClassRequest request, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioRequest<BookClassRequest> { UserName = user.Identity?.Name ?? string.Empty, Body = request, Cancel = ct }, studio);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioRequest<BookClassRequest> request, StudioService studio)
    {
        var (booking, replayed) = await studio.BookClassAsync(request.UserName, request.Body, request.Cancel);
        return replayed ? Results.Ok(booking) : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
