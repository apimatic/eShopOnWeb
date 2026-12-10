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

public class BookStudioClassRequest : StudioRequest
{
    public StudioClassBookingBody Body { get; init; } = new();
}

/// <summary>
/// Books the signed-in shopper into a class.
/// </summary>
public class BookStudioClassEndpoint : IEndpoint<IResult, BookStudioClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioClassBookingBody body, StudioService studio, ClaimsPrincipal user, CancellationToken aborted) =>
            {
                using var budget = StudioRequest.Budget(aborted);
                var request = new BookStudioClassRequest { UserName = user.Identity?.Name ?? string.Empty, Ct = budget.Token, Body = body };
                return await HandleAsync(request, studio);
            })
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookStudioClassRequest request, StudioService studio)
    {
        return Results.Ok(await studio.BookClassAsync(request.UserName, request.Body, request.Ct));
    }
}
