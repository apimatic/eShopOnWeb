using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Debts;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Asks Spinwheel for fresh balances on every debt that supports it, waits up to 60 seconds for the data, and answers
/// the shopper's debts. A refresh still running when the wait ends is picked up by the shopper's next request.
/// </summary>
public class RefreshDebtBalancesEndpoint : IEndpoint<IResult, ListDebtsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtManager debts, CancellationToken ct) =>
            {
                return await HandleAsync(new ListDebtsRequest(user, ct), debts);
            })
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ListDebtsRequest request, DebtManager debts) =>
        DebtEndpointSupport.Run(request.User, async shopper =>
        {
            var list = await debts.RefreshAsync(shopper, request.Aborted);
            return Results.Ok(ListDebtsResponse.From(request.CorrelationId(), list));
        });
}
