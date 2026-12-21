using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class RefreshDebtBalancesRequest : DebtRequestBase
{
    public RefreshDebtBalancesRequest(string buyerId, CancellationToken cancellationToken) : base(buyerId, cancellationToken) { }
}

/// <summary>
/// Asks Spinwheel for real-time balances on every debt that supports it, waits up to 60 seconds for them,
/// and answers with the shopper's debts. A retry while the refresh is running picks up the same refresh.
/// </summary>
public class RefreshDebtBalancesEndpoint : IEndpoint<IResult, RefreshDebtBalancesRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointSupport.BuyerId(user);
                if (buyerId is null)
                {
                    return DebtEndpointSupport.Unauthorized();
                }

                return await DebtEndpointSupport.RunAsync(() =>
                    HandleAsync(new RefreshDebtBalancesRequest(buyerId, cancellationToken), debtService));
            })
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(RefreshDebtBalancesRequest request, DebtService debtService)
    {
        var debts = await debtService.RefreshAsync(request.BuyerId, request.CancellationToken);
        return Results.Ok(new ListDebtsResponse(request.CorrelationId()) { Debts = debts });
    }
}
