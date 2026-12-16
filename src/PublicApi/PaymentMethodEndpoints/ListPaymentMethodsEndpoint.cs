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
/// Lists the signed-in shopper's saved cards.
/// </summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, MyOrdersRequest, PaymentWorkflowService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new MyOrdersRequest { BuyerId = EndpointHelpers.GetBuyerId(user) }, workflow, cancellationToken);
            })
            .Produces<PaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public Task<IResult> HandleAsync(MyOrdersRequest request, PaymentWorkflowService workflow)
    {
        return HandleAsync(request, workflow, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(MyOrdersRequest request, PaymentWorkflowService workflow, CancellationToken cancellationToken)
    {
        var response = await workflow.ListCardsAsync(request.BuyerId, cancellationToken);
        return Results.Ok(response);
    }
}
