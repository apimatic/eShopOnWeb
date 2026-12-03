using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassBookingRequest(ClaimsPrincipal User, ClassBookingBody Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, StudioClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ClassBookingBody body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioClassBookingRequest(user, body, ct), service))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassBookingRequest request, StudioService service)
    {
        var caller = StudioCaller.From(request.User);
        var booking = await service.BookClassAsync(caller.UserName, false, request.Body.ClassId, request.Body.Profile, request.Ct);
        return Results.Json(booking, statusCode: StatusCodes.Status201Created);
    }
}
