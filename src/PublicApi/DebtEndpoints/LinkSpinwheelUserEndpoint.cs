using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.DebtManager;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their Spinwheel user, once.
/// </summary>
public class LinkSpinwheelUserEndpoint : IEndpoint<IResult, LinkSpinwheelUserRequest, DebtManagerService>
{
    private readonly ILogger<LinkSpinwheelUserEndpoint> _logger;

    public LinkSpinwheelUserEndpoint(ILogger<LinkSpinwheelUserEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkSpinwheelUserRequest request, ClaimsPrincipal user, DebtManagerService debtManager, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointGuard.BuyerId(user);
                if (buyerId is null) return DebtEndpointGuard.NoIdentity();
                request.BuyerId = buyerId;
                request.RequestAborted = cancellationToken;
                return await HandleAsync(request, debtManager);
            })
            .Produces<LinkSpinwheelUserResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointGuard.Tag);
    }

    public Task<IResult> HandleAsync(LinkSpinwheelUserRequest request, DebtManagerService debtManager) =>
        DebtEndpointGuard.RunAsync(_logger, request, async () =>
        {
            var userId = await debtManager.LinkAsync(request.BuyerId, request.UserId, request.RequestAborted);
            return Results.Ok(new LinkSpinwheelUserResponse(request.CorrelationId()) { UserId = userId, Linked = true });
        });
}
