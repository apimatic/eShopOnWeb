using System.Linq;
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
/// Asks Spinwheel for up-to-date balances, waits up to 60 seconds for them, and answers with the debts.
/// </summary>
public class RefreshDebtBalancesEndpoint : IEndpoint<IResult, RefreshDebtBalancesRequest, DebtManagerService>
{
    private readonly ILogger<RefreshDebtBalancesEndpoint> _logger;

    public RefreshDebtBalancesEndpoint(ILogger<RefreshDebtBalancesEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtManagerService debtManager, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointGuard.BuyerId(user);
                if (buyerId is null) return DebtEndpointGuard.NoIdentity();
                return await HandleAsync(new RefreshDebtBalancesRequest { BuyerId = buyerId, RequestAborted = cancellationToken }, debtManager);
            })
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointGuard.Tag);
    }

    public Task<IResult> HandleAsync(RefreshDebtBalancesRequest request, DebtManagerService debtManager) =>
        DebtEndpointGuard.RunAsync(_logger, request, async () =>
        {
            var debts = await debtManager.RefreshBalancesAsync(request.BuyerId, request.RequestAborted);
            var response = new ListDebtsResponse(request.CorrelationId());
            response.Debts.AddRange(debts.Select(DebtDto.From));
            return Results.Ok(response);
        });
}
