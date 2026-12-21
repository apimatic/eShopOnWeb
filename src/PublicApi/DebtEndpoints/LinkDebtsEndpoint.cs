using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their Spinwheel user.
/// </summary>
public class LinkDebtsEndpoint : IEndpoint<IResult, LinkDebtsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkDebtsRequest? request, ClaimsPrincipal user, DebtManager debtManager, HttpContext context) =>
            {
                request ??= new LinkDebtsRequest();
                request.ShopperName = user.Identity?.Name;
                return await HandleAsync(request, debtManager, context.RequestAborted);
            })
            .Produces<LinkDebtsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointResults.Tag);
    }

    public Task<IResult> HandleAsync(LinkDebtsRequest request, DebtManager debtManager) =>
        HandleAsync(request, debtManager, default);

    private static Task<IResult> HandleAsync(LinkDebtsRequest request, DebtManager debtManager, System.Threading.CancellationToken requestAborted) =>
        DebtEndpointResults.RunAsync(async () =>
        {
            var userId = await debtManager.LinkAsync(request.ShopperName, request.UserId, requestAborted);
            return Results.Ok(new LinkDebtsResponse(request.CorrelationId()) { UserId = userId, Linked = true });
        });
}
