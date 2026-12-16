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
/// Saves a card for the signed-in shopper in PayPal's vault.
/// </summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardRequest, PaymentWorkflowService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardRequest request, ClaimsPrincipal user, PaymentWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                request.BuyerId = EndpointHelpers.GetBuyerId(user);
                return await HandleAsync(request, workflow, cancellationToken);
            })
            .Produces<SaveCardResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public Task<IResult> HandleAsync(SaveCardRequest request, PaymentWorkflowService workflow)
    {
        return HandleAsync(request, workflow, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(SaveCardRequest request, PaymentWorkflowService workflow, CancellationToken cancellationToken)
    {
        var response = await workflow.SaveCardAsync(request.BuyerId, request, cancellationToken);
        return Results.Created($"api/payment-methods/{response.PaymentMethodId}", response);
    }
}
