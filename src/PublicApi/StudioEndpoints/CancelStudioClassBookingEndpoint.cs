using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class CancelStudioBookingRequest : BaseRequest
{
    public CancelStudioBookingRequest(long bookingId) { BookingId = bookingId; }
    public long BookingId { get; }
}

/// <summary>
/// Cancels the signed-in shopper's own class booking
/// </summary>
public class CancelStudioClassBookingEndpoint : IEndpoint<IResult, CancelStudioBookingRequest, StudioBookingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, StudioBookingService bookings, ClaimsPrincipal user) =>
            {
                return await HandleAsync(new CancelStudioBookingRequest(bookingId), bookings, user);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(CancelStudioBookingRequest request, StudioBookingService bookings, ClaimsPrincipal user) =>
        StudioResults.RunAsync(async () =>
            Results.Ok(await bookings.CancelClassBookingAsync(StudioResults.CallerName(user), request.BookingId)));
}
