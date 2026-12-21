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
/// Lists every debt Spinwheel holds for the signed-in shopper.
/// </summary>
public class ListDebtsEndpoint : IEndpoint<IResult, ListDebtsRequest, DebtManagerService>
{
    private readonly ILogger<ListDebtsEndpoint> _logger;

    public ListDebtsEndpoint(ILogger<ListDebtsEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtManagerService debtManager, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointGuard.BuyerId(user);
                if (buyerId is null) return DebtEndpointGuard.NoIdentity();
                return await HandleAsync(new ListDebtsRequest { BuyerId = buyerId, RequestAborted = cancellationToken }, debtManager);
            })
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointGuard.Tag);
    }

    public Task<IResult> HandleAsync(ListDebtsRequest request, DebtManagerService debtManager) =>
        DebtEndpointGuard.RunAsync(_logger, request, async () =>
        {
            var debts = await debtManager.GetDebtsAsync(request.BuyerId, request.RequestAborted);
            var response = new ListDebtsResponse(request.CorrelationId());
            response.Debts.AddRange(debts.Select(DebtDto.From));
            return Results.Ok(response);
        });
}
