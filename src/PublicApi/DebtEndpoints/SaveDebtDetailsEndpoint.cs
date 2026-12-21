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

/// <summary>
/// Saves the account number, billing address or card expiry of one of the shopper's debts.
/// </summary>
public class SaveDebtDetailsEndpoint : IEndpoint<IResult, SaveDebtDetailsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, DebtDetailsDto? details, ClaimsPrincipal user, DebtManager debtManager, HttpContext context) =>
            {
                return await HandleAsync(new SaveDebtDetailsRequest(user.Identity?.Name, debtId, details), debtManager, context.RequestAborted);
            })
            .Produces<SaveDebtDetailsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointResults.Tag);
    }

    public Task<IResult> HandleAsync(SaveDebtDetailsRequest request, DebtManager debtManager) =>
        HandleAsync(request, debtManager, default);

    private static Task<IResult> HandleAsync(SaveDebtDetailsRequest request, DebtManager debtManager, CancellationToken requestAborted) =>
        DebtEndpointResults.RunAsync(async () =>
        {
            await debtManager.SaveDetailsAsync(request.ShopperName, request.DebtId, request.Details, requestAborted);
            return Results.Ok(new SaveDebtDetailsResponse(request.CorrelationId()) { DebtId = request.DebtId, Saved = true });
        });
}
