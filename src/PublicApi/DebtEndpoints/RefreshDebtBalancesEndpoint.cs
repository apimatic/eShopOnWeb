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
/// Asks Spinwheel for fresh balances on every debt that supports it, waits until they are ready and
/// answers with the shopper's debts. 409 when there is nothing to refresh, or when the refresh is
/// still running after 60 seconds (the next request picks that refresh up).
/// </summary>
public class RefreshDebtBalancesEndpoint : IEndpoint<IResult, RefreshDebtBalancesRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DebtManager debtManager, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var request = new RefreshDebtBalancesRequest { BuyerId = DebtEndpointSupport.BuyerId(user), RequestAborted = cancellationToken };
                return await HandleAsync(request, debtManager);
            })
            .NoStore()
            .Produces<ListDebtsResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(RefreshDebtBalancesRequest request, DebtManager debtManager) =>
        DebtEndpointSupport.Run(request, async buyerId =>
        {
            var debts = await debtManager.RefreshAsync(buyerId, request.RequestAborted);
            return Results.Ok(new ListDebtsResponse(request.CorrelationId()) { Debts = debts });
        });
}
