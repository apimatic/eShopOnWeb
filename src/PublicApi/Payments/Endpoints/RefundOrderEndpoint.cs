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

/// <summary>Refunds a fulfilled order in full or in part, idempotent per idempotencyKey</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundRequestDto body, ClaimsPrincipal user, PaymentService svc, ILogger<RefundOrderEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    var (o, r) = await svc.RefundAsync(PaymentEndpoint.UserOf(user), orderId, body); return Results.Ok(new { refundId = r.RefundId, refund = r, order = o });
                }))
            .WithTags("PaymentEndpoints");
    }
}
