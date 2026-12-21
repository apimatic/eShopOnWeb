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
/// Lists every debt Spinwheel holds for the signed-in shopper's linked Spinwheel user.
/// </summary>
public class ListDebtsEndpoint : IEndpoint<IResult, ListDebtsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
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
            var list = await debts.ListAsync(shopper, request.Aborted);
            return Results.Ok(ListDebtsResponse.From(request.CorrelationId(), list));
        });
}
