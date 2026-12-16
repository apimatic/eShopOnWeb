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
/// Authorizes (holds) the order total with PayPal using one-off card details or a saved card.
/// </summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentWorkflowService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                request.BuyerId = EndpointHelpers.GetBuyerId(user);
                return await HandleAsync(orderId, request, workflow, cancellationToken);
            })
            .Produces<PaymentStateResponse>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(PayOrderRequest request, PaymentWorkflowService workflow)
    {
        return HandleAsync(0, request, workflow, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(int orderId, PayOrderRequest request, PaymentWorkflowService workflow, CancellationToken cancellationToken)
    {
        var response = await workflow.PayOrderAsync(request.BuyerId, orderId, request, cancellationToken);
        return Results.Ok(response);
    }
}
