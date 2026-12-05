using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A front-desk operator places a shopper in any class in the timetable.
/// </summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingRequest? request, StudioService studio, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request?.Shopper)) throw new StudioException(400, "'shopper' is required.");
                var result = await studio.BookClassAsync(request.Shopper.Trim(), request.ClassId, null, true, ct);
                return Results.Ok(result);
            })
            .Produces<StudioClassBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
