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
/// Places an order from catalog items for the signed-in shopper.
/// </summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentWorkflowService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                request.BuyerId = EndpointHelpers.GetBuyerId(user);
                return await HandleAsync(request, workflow, cancellationToken);
            })
            .Produces<PlaceOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentWorkflowService workflow)
    {
        return HandleAsync(request, workflow, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentWorkflowService workflow, CancellationToken cancellationToken)
    {
        var response = await workflow.PlaceOrderAsync(request.BuyerId, request, cancellationToken);
        return Results.Created($"api/orders/{response.OrderId}", response);
    }
}
