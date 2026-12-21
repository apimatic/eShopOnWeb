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
/// Saves the account number, billing address or card expiry of one of the shopper's debts.
/// </summary>
public class SaveDebtDetailsEndpoint : IEndpoint<IResult, SaveDebtDetailsRequest, DebtManagerService>
{
    private readonly ILogger<SaveDebtDetailsEndpoint> _logger;

    public SaveDebtDetailsEndpoint(ILogger<SaveDebtDetailsEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, SaveDebtDetailsRequest request, ClaimsPrincipal user, DebtManagerService debtManager, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointGuard.BuyerId(user);
                if (buyerId is null) return DebtEndpointGuard.NoIdentity();
                request.DebtId = debtId;
                request.BuyerId = buyerId;
                request.RequestAborted = cancellationToken;
                return await HandleAsync(request, debtManager);
            })
            .Produces<SaveDebtDetailsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .WithTags(DebtEndpointGuard.Tag);
    }

    public Task<IResult> HandleAsync(SaveDebtDetailsRequest request, DebtManagerService debtManager) =>
        DebtEndpointGuard.RunAsync(_logger, request, async () =>
        {
            var debt = await debtManager.SaveDetailsAsync(request.BuyerId, request.DebtId, request.Details(), request.RequestAborted);
            return Results.Ok(new SaveDebtDetailsResponse(request.CorrelationId())
            {
                DebtId = request.DebtId,
                Saved = true,
                Debt = debt is null ? null : DebtDto.From(debt),
            });
        });
}
