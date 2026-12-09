using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Books the signed-in shopper into a one-to-one session.
/// </summary>
public class StudioAppointmentBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, HttpContext http, MindbodyGateway mb, StudioClientService clients, StudioBookingService bookings) =>
        {
            return await StudioEndpoint.RunAsync(http, mb, write: true, async ct => Results.Ok(await bookings.BookAppointmentAsync(await clients.GetCallerAsync(http.User), request, ct)));
        })
            .WithTags("StudioEndpoints");
    }
}
