using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Places an order from catalog items; it starts AwaitingPayment.</summary>
public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = ApiResults.Scheme)] (CreateOrderInput input, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    var order = await svc.CreateOrderAsync(ApiResults.Caller(user), input);
                    return Results.Json(new { orderId = order.OrderId, order }, statusCode: 201);
                }))
            .WithTags("PaymentEndpoints");
    }
}
