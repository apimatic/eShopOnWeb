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
/// Lists every debt Spinwheel holds for the signed-in shopper's linked Spinwheel user.
/// </summary>
public class ListDebtsEndpoint : IEndpoint<IResult, ListDebtsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtManager debtManager, HttpContext context) =>
            {
                return await HandleAsync(new ListDebtsRequest(user.Identity?.Name), debtManager, context.RequestAborted);
            })
            .Produces<ListDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointResults.Tag);
    }

    public Task<IResult> HandleAsync(ListDebtsRequest request, DebtManager debtManager) =>
        HandleAsync(request, debtManager, default);

    private static Task<IResult> HandleAsync(ListDebtsRequest request, DebtManager debtManager, CancellationToken requestAborted) =>
        DebtEndpointResults.RunAsync(async () =>
        {
            var debts = await debtManager.ListDebtsAsync(request.ShopperName, requestAborted);
            return Results.Ok(new ListDebtsResponse(request.CorrelationId()) { Debts = debts });
        });
}
