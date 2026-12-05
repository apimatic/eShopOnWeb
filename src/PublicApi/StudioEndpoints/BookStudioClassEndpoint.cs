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
/// Books the signed-in shopper into a class
/// </summary>
public class BookStudioClassEndpoint : IEndpoint<IResult, BookStudioClassRequest, StudioServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([FromBody] BookStudioClassBody? body, ClaimsPrincipal user, StudioServices services, CancellationToken ct) =>
            {
                var request = new BookStudioClassRequest { Body = body };
                request.UserName = StudioHttp.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, services);
            })
            .Produces<object>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookStudioClassRequest request, StudioServices services)
    {
        return await StudioHttp.RunAsync(request.Cancellation, services.Logger, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.UserName)) return StudioHttp.Error(401, "The token carries no user name.");
            if (request.Body?.ClassId is not > 0) return StudioHttp.Error(400, "classId is required.");
            var shopper = await services.Clients.ResolveShopperAsync(request.UserName, ct);
            var booking = await services.Bookings.BookClassAsync(shopper, request.Body.ClassId.Value, request.Body, false, ct);
            return Results.Ok(new StudioBookingResponse(request.CorrelationId(), booking));
        });
    }
}
