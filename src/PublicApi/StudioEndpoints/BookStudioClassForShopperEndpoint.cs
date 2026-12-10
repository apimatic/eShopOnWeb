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

public class BookStudioClassForShopperRequest : StudioRequest
{
    public StudioAdminClassBookingBody Body { get; init; } = new();
}

/// <summary>
/// Places a shopper in any class of the timetable (front desk).
/// </summary>
public class BookStudioClassForShopperEndpoint : IEndpoint<IResult, BookStudioClassForShopperRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingBody body, StudioService studio, ClaimsPrincipal user, CancellationToken aborted) =>
            {
                using var budget = StudioRequest.Budget(aborted);
                var request = new BookStudioClassForShopperRequest { UserName = user.Identity?.Name ?? string.Empty, Ct = budget.Token, Body = body };
                return await HandleAsync(request, studio);
            })
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookStudioClassForShopperRequest request, StudioService studio)
    {
        return Results.Ok(await studio.BookClassForShopperAsync(request.Body.Shopper, request.Body.ClassId, request.Ct));
    }
}
