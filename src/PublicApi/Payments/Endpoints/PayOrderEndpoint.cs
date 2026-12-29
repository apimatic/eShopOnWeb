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

/// <summary>Authorizes (holds) the order total with a one-off card or a saved card</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayRequest body, ClaimsPrincipal user, PaymentService svc, ILogger<PayOrderEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    var o = await svc.PayAsync(PaymentEndpoint.UserOf(user), orderId, body); return Results.Ok(new { orderId, order = o });
                }))
            .WithTags("PaymentEndpoints");
    }
}
