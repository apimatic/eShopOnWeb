using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their existing Spinwheel user. Idempotent: a
/// repeat call (such as the mobile app retrying) simply re-saves the same link.
/// </summary>
public class LinkUserEndpoint : IEndpoint<IResult, LinkUserRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (LinkUserRequest request, HttpContext context) => await HandleAsync(request, context))
            .Produces<LinkUserResponse>()
            .WithTags("DebtEndpoints");
    }

    public Task<IResult> HandleAsync(LinkUserRequest request, HttpContext context)
    {
        var shopperId = DebtEndpointHelpers.GetShopperId(context);
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            return Task.FromResult(DebtEndpointHelpers.Error(StatusCodes.Status401Unauthorized,
                "The request is not authenticated."));
        }

        var userId = request?.UserId?.Trim();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Task.FromResult(DebtEndpointHelpers.Error(StatusCodes.Status400BadRequest,
                "A Spinwheel userId is required."));
        }

        var links = context.RequestServices.GetRequiredService<ISpinwheelUserLinkStore>();
        links.Link(shopperId, userId);

        return Task.FromResult(Results.Ok(new LinkUserResponse { UserId = userId, Linked = true }));
    }
}
