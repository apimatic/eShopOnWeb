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
/// Books the signed-in shopper into a class.
/// </summary>
public class StudioClassBookEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, HttpContext http, MindbodyGateway mb, StudioClientService clients, StudioBookingService bookings) =>
        {
            return await StudioEndpoint.RunAsync(http, mb, write: true, async ct => Results.Ok(await bookings.BookClassAsync(await clients.GetCallerAsync(http.User), request.ClassId, request.Profile, asStaff: false, ct)));
        })
            .WithTags("StudioEndpoints");
    }
}
