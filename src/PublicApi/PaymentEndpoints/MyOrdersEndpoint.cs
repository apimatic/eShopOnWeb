using System;
using System.Collections.Generic;
using System.Linq;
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

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IOrderPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(httpContext, paymentService, cancellationToken);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IOrderPaymentService paymentService,
        CancellationToken cancellationToken)
    {
        var username = PaymentEndpointHelpers.GetUsername(httpContext);
        var orders = await paymentService.GetOrdersAsync(username, cancellationToken);
        var response = new MyOrdersResponse();
        foreach (var order in orders)
        {
            var refunds = await paymentService.GetRefundsAsync(order.Id, cancellationToken);
            response.Orders.Add(new OrderPaymentSummary
            {
                OrderId = order.Id,
                Status = order.PaymentStatus.ToString(),
                PaymentStatus = order.PaymentStatus.ToString(),
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = order.Currency,
                PaymentMethod = order.PaymentMethodDescription,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.PayPalAuthorizationId,
                AuthorizationStatus = order.AuthorizationStatus,
                AuthorizationExpiresAt = order.AuthorizationExpiresAt,
                AuthorizedAt = order.AuthorizedAt,
                CaptureId = order.CapturedPaymentId,
                CaptureStatus = order.CaptureStatus,
                CapturedAmount = order.CapturedAmount,
                PayPalFee = order.PayPalFee,
                NetAmount = order.NetAmount,
                RefundedAmount = order.RefundedAmount,
                FulfilledAt = order.FulfilledAt,
                CancelledAt = order.CancelledAt,
                Items = order.OrderItems.Select(item => new OrderItemSummary
                {
                    CatalogItemId = item.ItemOrdered.CatalogItemId,
                    ProductName = item.ItemOrdered.ProductName,
                    UnitPrice = item.UnitPrice,
                    Units = item.Units
                }).ToList(),
                Refunds = refunds.Select(refund => new RefundSummary
                {
                    RefundId = refund.PayPalRefundId,
                    Amount = refund.Amount,
                    Status = refund.Status,
                    IdempotencyKey = refund.IdempotencyKey,
                    CreatedAt = refund.CreatedAt,
                    CompletedAt = refund.CompletedAt
                }).ToList()
            });
        }

        return Results.Ok(response);
    }
}

public class MyOrdersResponse : BaseResponse
{
    public List<OrderPaymentSummary> Orders { get; set; } = new();
}

public class OrderPaymentSummary
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public string? PaymentMethod { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<OrderItemSummary> Items { get; set; } = new();
    public List<RefundSummary> Refunds { get; set; } = new();
}

public class OrderItemSummary
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class RefundSummary
{
    public string? RefundId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
