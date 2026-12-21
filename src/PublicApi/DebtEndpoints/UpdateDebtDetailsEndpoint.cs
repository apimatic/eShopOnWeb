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
/// Saves the account number, billing address or card expiry of one of the shopper's debts.
/// 404 when Spinwheel does not know the debt.
/// </summary>
public class UpdateDebtDetailsEndpoint : IEndpoint<IResult, UpdateDebtDetailsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, UpdateDebtDetailsRequest request, DebtManager debtManager, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                request.DebtId = debtId;
                request.BuyerId = DebtEndpointSupport.BuyerId(user);
                request.RequestAborted = cancellationToken;
                return await HandleAsync(request, debtManager);
            })
            .NoStore()
            .Produces<UpdateDebtDetailsResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(UpdateDebtDetailsRequest request, DebtManager debtManager) =>
        DebtEndpointSupport.Run(request, async buyerId =>
        {
            var debt = await debtManager.SaveDetailsAsync(buyerId, request.DebtId, request.ToDetails(), request.RequestAborted);
            return Results.Ok(new UpdateDebtDetailsResponse(request.CorrelationId())
            {
                DebtId = request.DebtId,
                Saved = true,
                Debt = debt,
            });
        });
}
