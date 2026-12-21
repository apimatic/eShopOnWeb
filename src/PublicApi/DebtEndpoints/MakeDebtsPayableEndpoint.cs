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
/// Saves the details of several debts, each on its own, then reports which debts can now be paid.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MakeDebtsPayableRequest request, DebtManager debtManager, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                request.BuyerId = DebtEndpointSupport.BuyerId(user);
                request.RequestAborted = cancellationToken;
                return await HandleAsync(request, debtManager);
            })
            .NoStore()
            .Produces<MakeDebtsPayableResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(MakeDebtsPayableRequest request, DebtManager debtManager) =>
        DebtEndpointSupport.Run(request, async buyerId =>
        {
            var results = await debtManager.MakePayableAsync(buyerId, request.Debts, request.RequestAborted);
            return Results.Ok(new MakeDebtsPayableResponse(request.CorrelationId()) { Debts = results });
        });
}
