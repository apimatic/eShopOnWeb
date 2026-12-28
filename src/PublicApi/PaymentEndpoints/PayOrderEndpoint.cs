using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Authorizes (holds) the order total on a card or a saved card; nothing is captured yet.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                    Results.Ok(await orders.PayAsync(PaymentEndpointSupport.Buyer(user), orderId, request ?? new PayOrderRequest(null, null), ct))))
            .WithTags(PaymentEndpointSupport.Tag);
    }
}
