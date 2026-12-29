using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Refunds (fully or partly) the captured payment of the caller's own order. Idempotent per caller key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public record RefundRequest(decimal? Amount, string? IdempotencyKey);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundRequest request, HttpRequest http, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                var key = request.IdempotencyKey ?? http.Headers["Idempotency-Key"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(key))
                    throw new PaymentException(400, "invalid_request", "idempotencyKey (body) or an Idempotency-Key header is required.");
                var o = await service.RefundAsync(orderId, EndpointUser.Buyer(user), key, request.Amount, ct);
                return Results.Ok(new
                {
                    refundId = o.Refund.RefundId,
                    status = o.Refund.Status,
                    amount = o.Refund.Amount,
                    currency = o.Refund.Currency,
                    replayed = o.Replayed,
                    order = o.Order,
                });
            })
            .WithTags("PaymentEndpoints");
    }
}
