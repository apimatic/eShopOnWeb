using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderRequest
{
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied key; may alternatively be sent in the Idempotency-Key header.</summary>
    public string? IdempotencyKey { get; set; }
}

public class RefundOrderResponse
{
    public string? RefundId { get; set; }
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public OrderView Order { get; set; } = null!;
}

/// <summary>Refunds a fulfilled order's captured payment, in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest? request, HttpRequest http, ClaimsPrincipal user, OrderPaymentService service) =>
            {
                var key = request?.IdempotencyKey;
                if (string.IsNullOrWhiteSpace(key)) key = http.Headers["Idempotency-Key"].ToString();
                var (order, refund) = await service.RefundAsync(Caller.BuyerId(user), orderId, request?.Amount, key);
                return Results.Ok(new RefundOrderResponse
                {
                    RefundId = refund.RefundId, OrderId = order.OrderId, Amount = refund.Amount, Status = refund.Status,
                    IdempotencyKey = refund.IdempotencyKey, OrderStatus = order.Status,
                    RefundedAmount = order.Payment?.RefundedAmount ?? 0, RefundableAmount = order.Payment?.RefundableAmount ?? 0,
                    Order = order,
                });
            })
            .Produces<RefundOrderResponse>()
            .WithTags("PaymentEndpoints");
    }
}
