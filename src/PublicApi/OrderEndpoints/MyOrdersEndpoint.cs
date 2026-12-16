using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Lists the signed-in shopper's orders with their payment state.
/// </summary>
public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, PaymentWorkflowService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new MyOrdersRequest { BuyerId = EndpointHelpers.GetBuyerId(user) }, workflow, cancellationToken);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(MyOrdersRequest request, PaymentWorkflowService workflow)
    {
        return HandleAsync(request, workflow, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(MyOrdersRequest request, PaymentWorkflowService workflow, CancellationToken cancellationToken)
    {
        var response = await workflow.GetMyOrdersAsync(request.BuyerId, cancellationToken);
        return Results.Ok(response);
    }
}
