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

public class BookStudioAppointmentRequest : StudioRequest
{
    public StudioAppointmentBookingBody Body { get; init; } = new();
}

/// <summary>
/// Books the signed-in shopper into a one-to-one session.
/// </summary>
public class BookStudioAppointmentEndpoint : IEndpoint<IResult, BookStudioAppointmentRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAppointmentBookingBody body, StudioService studio, ClaimsPrincipal user, CancellationToken aborted) =>
            {
                using var budget = StudioRequest.Budget(aborted);
                var request = new BookStudioAppointmentRequest { UserName = user.Identity?.Name ?? string.Empty, Ct = budget.Token, Body = body };
                return await HandleAsync(request, studio);
            })
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookStudioAppointmentRequest request, StudioService studio)
    {
        return Results.Ok(await studio.BookAppointmentAsync(request.UserName, request.Body, request.Ct));
    }
}
