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

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService orders, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                {
                    var order = await orders.PlaceOrderAsync(PaymentEndpointSupport.Buyer(user), request, ct);
                    return Results.Json(new { orderId = order.OrderId, order }, statusCode: StatusCodes.Status201Created);
                }))
            .WithTags(PaymentEndpointSupport.Tag);
    }
}
