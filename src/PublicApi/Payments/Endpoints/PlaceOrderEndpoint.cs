using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments.Endpoints;

/// <summary>Places an order from catalog items; it starts awaiting payment</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest body, ClaimsPrincipal user, PaymentService svc, ILogger<PlaceOrderEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    var o = await svc.PlaceOrderAsync(PaymentEndpoint.UserOf(user), body); return Results.Json(new { orderId = o.OrderId, order = o }, statusCode: 201);
                }))
            .WithTags("PaymentEndpoints");
    }
}
