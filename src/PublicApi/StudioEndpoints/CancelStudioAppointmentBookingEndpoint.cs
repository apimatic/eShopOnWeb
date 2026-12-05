using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Cancels a appointment booking the signed-in shopper made
/// </summary>
public class CancelStudioAppointmentBookingEndpoint : IEndpoint<IResult, CancelStudioBookingRequest, StudioServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioServices services, CancellationToken ct) =>
            {
                var request = new CancelStudioBookingRequest { BookingId = bookingId };
                request.UserName = StudioHttp.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, services);
            })
            .Produces<object>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelStudioBookingRequest request, StudioServices services)
    {
        return await StudioHttp.RunAsync(request.Cancellation, services.Logger, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.UserName)) return StudioHttp.Error(401, "The token carries no user name.");
            var id = StudioHttp.ParseId(request.BookingId, "bookingId");
            var shopper = await services.Clients.ResolveShopperAsync(request.UserName, ct);
            await services.Bookings.CancelAppointmentBookingAsync(shopper, id, ct);
            return Results.Ok(new CancelStudioBookingResponse(request.CorrelationId(), id));
        });
    }
}
