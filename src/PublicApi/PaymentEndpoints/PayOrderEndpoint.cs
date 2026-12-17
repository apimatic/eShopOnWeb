using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest? request, ClaimsPrincipal user, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentEndpointHelpers.GetUserName(user);
                if (string.IsNullOrWhiteSpace(buyerId))
                {
                    return Results.Unauthorized();
                }

                request ??= new PayOrderRequest();
                var savedPaymentMethodId = PaymentEndpointHelpers.GetSavedPaymentMethodId(request);
                var card = string.IsNullOrWhiteSpace(savedPaymentMethodId)
                    ? PaymentEndpointHelpers.GetCardInput(request)
                    : null;

                var order = await paymentService.PayOrderAsync(
                    buyerId!,
                    orderId,
                    card,
                    savedPaymentMethodId,
                    cancellationToken);
                var response = PaymentEndpointHelpers.BuildOrderResponse(order, paymentService.Currency);
                return Results.Ok(response);
            })
            .WithTags("OrderPaymentEndpoints");
    }
}
