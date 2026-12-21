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
/// Asks Spinwheel for fresh balances on every debt that supports it, waits up to 60 seconds for them,
/// and answers with the shopper's debts. A refresh still running is picked up by the shopper's next request.
/// </summary>
public class RefreshDebtsEndpoint : IEndpoint<IResult, ListDebtsRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
                await DebtEndpointSupport.RunAsync(user, buyerId =>
                    HandleAsync(new ListDebtsRequest(buyerId, cancellationToken), debtService)))
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(ListDebtsRequest request, DebtService debtService)
    {
        var debts = await debtService.RefreshAsync(request.BuyerId, request.CancellationToken);
        var response = new ListDebtsResponse(request.CorrelationId());
        response.Debts.AddRange(debts);
        return Results.Ok(response);
    }
}
