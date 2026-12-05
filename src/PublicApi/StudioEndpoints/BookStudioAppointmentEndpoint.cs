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
/// Books the signed-in shopper into a one-to-one session
/// </summary>
public class BookStudioAppointmentEndpoint : IEndpoint<IResult, BookStudioAppointmentRequest, StudioServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([FromBody] BookStudioAppointmentBody? body, ClaimsPrincipal user, StudioServices services, CancellationToken ct) =>
            {
                var request = new BookStudioAppointmentRequest { Body = body };
                request.UserName = StudioHttp.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, services);
            })
            .Produces<object>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookStudioAppointmentRequest request, StudioServices services)
    {
        return await StudioHttp.RunAsync(request.Cancellation, services.Logger, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.UserName)) return StudioHttp.Error(401, "The token carries no user name.");
            var body = request.Body;
            if (body?.SessionTypeId is not > 0) return StudioHttp.Error(400, "sessionTypeId is required.");
            if (body.StartTime is null) return StudioHttp.Error(400, "startTime is required (ISO-8601 with its UTC offset).");
            var shopper = await services.Clients.ResolveShopperAsync(request.UserName, ct);
            var booking = await services.Bookings.BookAppointmentAsync(
                shopper, body.SessionTypeId.Value, body.StartTime.Value, body.StaffId, body.LocationId, body, ct);
            return Results.Ok(new StudioBookingResponse(request.CorrelationId(), booking));
        });
    }
}
