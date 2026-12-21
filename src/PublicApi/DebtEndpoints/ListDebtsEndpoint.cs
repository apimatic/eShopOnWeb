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
/// Lists every debt Spinwheel holds for the shopper's linked user.
/// </summary>
public class ListDebtsEndpoint : IEndpoint<IResult, ListDebtsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DebtManager debtManager, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var request = new ListDebtsRequest { BuyerId = DebtEndpointSupport.BuyerId(user), RequestAborted = cancellationToken };
                return await HandleAsync(request, debtManager);
            })
            .NoStore()
            .Produces<ListDebtsResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ListDebtsRequest request, DebtManager debtManager) =>
        DebtEndpointSupport.Run(request, async buyerId =>
        {
            var debts = await debtManager.ListAsync(buyerId, request.RequestAborted);
            return Results.Ok(new ListDebtsResponse(request.CorrelationId()) { Debts = debts });
        });
}
