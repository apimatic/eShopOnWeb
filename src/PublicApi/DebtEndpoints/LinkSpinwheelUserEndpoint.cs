using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their existing Spinwheel user. Repeating it with the same userId
/// answers the same success.
/// </summary>
public class LinkSpinwheelUserEndpoint : IEndpoint<IResult, LinkSpinwheelUserRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkSpinwheelUserRequest request, DebtManager debtManager, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                request.BuyerId = DebtEndpointSupport.BuyerId(user);
                request.RequestAborted = cancellationToken;
                return await HandleAsync(request, debtManager);
            })
            .NoStore()
            .Produces<LinkSpinwheelUserResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(LinkSpinwheelUserRequest request, DebtManager debtManager) =>
        DebtEndpointSupport.Run(request, async buyerId =>
        {
            var userId = await debtManager.LinkAsync(buyerId, request.UserId, request.RequestAborted);
            return Results.Ok(new LinkSpinwheelUserResponse(request.CorrelationId()) { UserId = userId, Linked = true });
        });
}
