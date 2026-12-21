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
/// Asks Spinwheel for fresh balances on every debt that supports it, waits up to 60 seconds for them, and answers with
/// the shopper's debts. A refresh still running after that is picked up by the shopper's next refresh request.
/// </summary>
public class RefreshDebtsEndpoint : IEndpoint<IResult, RefreshDebtsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtManager debtManager, HttpContext context) =>
            {
                return await HandleAsync(new RefreshDebtsRequest(user.Identity?.Name), debtManager, context.RequestAborted);
            })
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointResults.Tag);
    }

    public Task<IResult> HandleAsync(RefreshDebtsRequest request, DebtManager debtManager) =>
        HandleAsync(request, debtManager, default);

    private static Task<IResult> HandleAsync(RefreshDebtsRequest request, DebtManager debtManager, CancellationToken requestAborted) =>
        DebtEndpointResults.RunAsync(async () =>
        {
            var debts = await debtManager.RefreshAsync(request.ShopperName, requestAborted);
            return Results.Ok(new ListDebtsResponse(request.CorrelationId()) { Debts = debts });
        });
}
