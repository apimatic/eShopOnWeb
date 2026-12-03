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

public record StudioAppointmentBookingRequest(ClaimsPrincipal User, AppointmentBookingBody Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, StudioAppointmentBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, AppointmentBookingBody body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioAppointmentBookingRequest(user, body, ct), service))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAppointmentBookingRequest request, StudioService service)
    {
        var caller = StudioCaller.From(request.User);
        var booking = await service.BookAppointmentAsync(caller.UserName, request.Body, request.Ct);
        return Results.Json(booking, statusCode: StatusCodes.Status201Created);
    }
}
