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
/// Saves the details entered for each debt, then reports, for every debt sent, whether its details were saved and
/// whether Spinwheel can now pay it. One debt's rejected details do not stop the others.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MakeDebtsPayableRequest? request, ClaimsPrincipal user, DebtManager debtManager, HttpContext context) =>
            {
                request ??= new MakeDebtsPayableRequest();
                request.ShopperName = user.Identity?.Name;
                return await HandleAsync(request, debtManager, context.RequestAborted);
            })
            .Produces<MakeDebtsPayableResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointResults.Tag);
    }

    public Task<IResult> HandleAsync(MakeDebtsPayableRequest request, DebtManager debtManager) =>
        HandleAsync(request, debtManager, default);

    private static Task<IResult> HandleAsync(MakeDebtsPayableRequest request, DebtManager debtManager, CancellationToken requestAborted) =>
        DebtEndpointResults.RunAsync(async () =>
        {
            var results = await debtManager.MakePayableAsync(request.ShopperName, request.Debts, requestAborted);
            return Results.Ok(new MakeDebtsPayableResponse(request.CorrelationId()) { Debts = results });
        });
}
