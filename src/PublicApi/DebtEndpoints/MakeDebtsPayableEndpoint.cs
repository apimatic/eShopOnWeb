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
/// Saves the details the shopper entered for several debts, then reports which debts can now be paid.
/// A debt whose details are refused does not stop the others.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, DebtManagerService>
{
    private readonly ILogger<MakeDebtsPayableEndpoint> _logger;

    public MakeDebtsPayableEndpoint(ILogger<MakeDebtsPayableEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MakeDebtsPayableRequest request, ClaimsPrincipal user, DebtManagerService debtManager, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointGuard.BuyerId(user);
                if (buyerId is null) return DebtEndpointGuard.NoIdentity();
                request.BuyerId = buyerId;
                request.RequestAborted = cancellationToken;
                return await HandleAsync(request, debtManager);
            })
            .Produces<MakeDebtsPayableResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .WithTags(DebtEndpointGuard.Tag);
    }

    public Task<IResult> HandleAsync(MakeDebtsPayableRequest request, DebtManagerService debtManager) =>
        DebtEndpointGuard.RunAsync(_logger, request, async () =>
        {
            var results = await debtManager.MakePayableAsync(request.BuyerId, request.Debts, request.RequestAborted);
            var response = new MakeDebtsPayableResponse(request.CorrelationId());
            response.Debts.AddRange(results.Select(r => new PayableDebtResultDto
            {
                DebtId = r.DebtId,
                Saved = r.Saved,
                Reason = r.Reason,
                CanBePaid = r.CanBePaid,
            }));
            return Results.Ok(response);
        });
}
